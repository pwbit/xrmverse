using System.Text.RegularExpressions;
using FluentAssertions;

namespace Xrmd.Repository.Tests;

/// <summary>
/// S.2f6c1: the Web API's record team, role privilege, email, workflow and queue operations (<c>RecordTeamActions</c>,
/// <c>RolePrivilegeActions</c>, <c>EmailActions</c>, <c>ExecuteWorkflowAction</c>, <c>QueueActions</c>) run on the organization
/// service's model door. Each file uses no SDK namespace, and every model request it builds is made in one place, <c>DoorRequest</c>, whose
/// name comes from the <c>DoorMessage</c> enum (names the model door takes), the rule <see cref="WebApiBulkModelTests"/> sets for the bulk actions.
/// </summary>
public sealed class WebApiActionModelTests
{
    private static readonly string[] RouteFiles =
    [
        "src/Xrmd.WebApi/RecordTeamActions.cs", "src/Xrmd.WebApi/RolePrivilegeActions.cs", "src/Xrmd.WebApi/EmailActions.cs",
        "src/Xrmd.WebApi/ExecuteWorkflowAction.cs", "src/Xrmd.WebApi/QueueActions.cs",
    ];

    [Fact]
    public void Action_routes_are_sdk_free()
    {
        ArchitectureTests.GitLsFiles("src/Xrmd.WebApi").Should().Contain(RouteFiles);
        foreach (var path in RouteFiles)
            SdkUsageTests.UsesSdk(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, path))).Should().BeFalse(path);
    }

    /// <summary>
    /// Each route file builds its model requests in one place only: a single <c>new Request</c> and a single <c>Name =</c> in the file,
    /// both inside the expression-bodied <c>DoorRequest</c>, whose <c>Name</c> is a <c>DoorMessage</c>; every request sent through
    /// <c>ExecuteAsync</c> is built by it, directly, through a variable assigned from it, or through a member of the file declared
    /// <c>static Request {name}(</c> whose every <c>return</c> (or expression body) answers <c>DoorRequest(</c>, or through a parameter
    /// <c>Request {argument}</c> of the one member of the file that sends it, every call of which passes such a request there; the <c>DoorMessage</c>
    /// names are names the door takes (<c>WebApiActionProbeTests.Action_routes_send_only_door_messages</c> checks them against the door
    /// itself).
    /// </summary>
    [Fact]
    public void Action_routes_build_only_door_requests()
    {
        foreach (var path in RouteFiles)
        {
            var code = SdkUsageTests.WithoutComments(File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot, path)));
            WebApiRecordModelTests.NewRequest.Matches(code).Should().ContainSingle("every model request of {0} is built by DoorRequest", path);
            var names = WebApiRecordModelTests.NameInitializer.Matches(code);
            names.Should().ContainSingle("only DoorRequest names a request in {0}", path);

            var door = Regex.Match(code, @"private static Request DoorRequest\(DoorMessage message[^)]*\)\s*=>[^;]*;", RegexOptions.CultureInvariant);
            door.Success.Should().BeTrue("DoorRequest of {0} is an expression-bodied member taking a DoorMessage", path);
            door.Value.Should().MatchRegex(WebApiRecordModelTests.NewRequest.ToString()).And.MatchRegex(@"Name\s*=\s*message\.ToString\(\)");
            var calls = Regex.Matches(code, @"\.ExecuteAsync\(\s*([^,)]+)", RegexOptions.CultureInvariant);
            calls.Should().NotBeEmpty("{0} sends its requests to the door", path);
            foreach (Match call in calls)
            {
                var argument = call.Groups[1].Value.Trim();
                if (argument.StartsWith("DoorRequest(", StringComparison.Ordinal)) continue;
                if (Regex.Match(argument, @"^(\w+)\(", RegexOptions.CultureInvariant) is { Success: true } builder)
                {
                    BuilderAnswersDoorRequest(code, builder.Groups[1].Value)
                        .Should().BeTrue($"'{builder.Groups[1].Value}' of {path}, whose request is sent to the door, answers DoorRequest");
                    continue;
                }
                if (ForwardedParameterIsDoorRequest(code, argument, call.Index)) continue;
                Regex.IsMatch(code, $@"\b{Regex.Escape(argument)}\s*=\s*DoorRequest\(", RegexOptions.CultureInvariant)
                    .Should().BeTrue($"'{argument}' sent to the door by {path} is built by DoorRequest");
            }
            (names[0].Index >= door.Index && names[0].Index < door.Index + door.Length).Should().BeTrue("the one Name = of {0} is DoorRequest's", path);
            Regex.Match(code, @"private enum DoorMessage\s*\{([^}]*)\}", RegexOptions.CultureInvariant).Groups[1].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Should().NotBeEmpty().And.BeSubsetOf(WebApiRelationModelTests.DoorNames, "the door takes these names");
        }
    }

    /// <summary>
    /// True when <paramref name="code"/> declares exactly one member <c>static Request {name}(</c> whose expression body, or every
    /// <c>return</c> of its block body (at least one), starts with <c>DoorRequest(</c>.
    /// </summary>
    internal static bool BuilderAnswersDoorRequest(string code, string name)
    {
        var declarations = Regex.Matches(code, $@"\bstatic Request {Regex.Escape(name)}\(", RegexOptions.CultureInvariant);
        if (declarations.Count != 1) return false;
        var close = ClosingOf(code, declarations[0].Index + declarations[0].Length - 1, '(', ')');
        if (close < 0) return false;
        var rest = code[(close + 1)..].TrimStart();
        if (rest.StartsWith("=>", StringComparison.Ordinal))
            return rest[2..].TrimStart().StartsWith("DoorRequest(", StringComparison.Ordinal);
        if (!rest.StartsWith('{')) return false;
        var start = code.IndexOf('{', close);
        var end = ClosingOf(code, start, '{', '}');
        if (end < 0) return false;
        var returns = Regex.Matches(code[start..end], @"\breturn\b\s*([^;]*)", RegexOptions.CultureInvariant);
        return returns.Count > 0 && returns.All(r => r.Groups[1].Value.StartsWith("DoorRequest(", StringComparison.Ordinal));
    }

    /// <summary>
    /// True when the request <paramref name="argument"/> sent at <paramref name="at"/> is the parameter <c>Request {argument}</c> of the
    /// one member of <paramref name="code"/> whose body holds the call, that parameter is not assigned in the body, and every call of
    /// that member in the file (at least one) passes there <c>DoorRequest(…)</c> or a builder that answers it
    /// (<see cref="BuilderAnswersDoorRequest"/>).
    /// </summary>
    internal static bool ForwardedParameterIsDoorRequest(string code, string argument, int at)
    {
        foreach (Match declaration in Regex.Matches(code, @"\bstatic\s+[\w<>?,\s]*?\b(\w+)\(", RegexOptions.CultureInvariant))
        {
            var open = declaration.Index + declaration.Length - 1;
            var close = ClosingOf(code, open, '(', ')');
            if (close < 0) continue;
            var parameters = SplitTopLevel(code[(open + 1)..close]);
            var position = parameters.FindIndex(p => Regex.IsMatch(p, $@"^Request\s+{Regex.Escape(argument)}$", RegexOptions.CultureInvariant));
            if (position < 0) continue;
            var start = code.IndexOf('{', close);
            var end = start < 0 ? -1 : ClosingOf(code, start, '{', '}');
            if (end < 0 || at < start || at > end) continue;
            var name = declaration.Groups[1].Value;
            if (Regex.Matches(code, $@"\bstatic\s+[\w<>?,\s]*?\b{Regex.Escape(name)}\(", RegexOptions.CultureInvariant).Count != 1) return false;
            if (Regex.IsMatch(code[start..end], $@"\b{Regex.Escape(argument)}\s*=(?!=)", RegexOptions.CultureInvariant)) return false;
            var calls = Regex.Matches(code, $@"(?<![\w.])(?<!static\s[\w<>?,\s]*){Regex.Escape(name)}\(", RegexOptions.CultureInvariant)
                .Where(c => c.Index != declaration.Index + declaration.Length - name.Length - 1).ToList();
            if (calls.Count == 0) return false;
            foreach (var c in calls)
            {
                var callOpen = c.Index + c.Length - 1;
                var callClose = ClosingOf(code, callOpen, '(', ')');
                if (callClose < 0) return false;
                var arguments = SplitTopLevel(code[(callOpen + 1)..callClose]);
                if (arguments.Count != parameters.Count) return false;
                var given = arguments[position];
                if (given.StartsWith("DoorRequest(", StringComparison.Ordinal)) continue;
                if (Regex.Match(given, @"^(\w+)\(", RegexOptions.CultureInvariant) is { Success: true } builder
                    && BuilderAnswersDoorRequest(code, builder.Groups[1].Value)) continue;
                return false;
            }
            return true;
        }
        return false;
    }

    /// <summary>The comma-separated items of <paramref name="list"/> outside brackets (a lambda's <c>=&gt;</c> is not one), trimmed.</summary>
    private static List<string> SplitTopLevel(string list)
    {
        var items = new List<string>();
        var depth = 0;
        var from = 0;
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] is '(' or '[' or '{' or '<') depth++;
            else if (list[i] is ')' or ']' or '}' || (list[i] == '>' && (i == 0 || list[i - 1] != '='))) depth--;
            else if (list[i] == ',' && depth == 0)
            {
                items.Add(list[from..i].Trim());
                from = i + 1;
            }
        }
        if (list[from..].Trim() is { Length: > 0 } last) items.Add(last);
        return items;
    }

    /// <summary>The index of the bracket closing the one at <paramref name="open"/>, or -1.</summary>
    private static int ClosingOf(string code, int open, char opening, char closing)
    {
        var depth = 0;
        for (var i = open; i < code.Length; i++)
        {
            if (code[i] == opening) depth++;
            else if (code[i] == closing && --depth == 0) return i;
        }
        return -1;
    }
}
