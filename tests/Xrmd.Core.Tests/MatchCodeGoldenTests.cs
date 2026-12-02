using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Core.Duplicates;
using Xrmd.Core.Errors;
using static Xrmd.Metadata.DuplicateDetectionSchema;

namespace Xrmd.Core.Tests;

/// <summary>
/// S.2e4b, Task 1: the normalized value and the match codes of each value kind (Review Focus 1), captured on the code before the
/// match codes moved from the SDK types onto the model. Each case is written as <c>{case}: {normalized | fault} {one} {two}</c>: the
/// value <see cref="MatchCode.Normalize"/> gives for an Exact Match condition on the column (or the fault it throws), then the hex of
/// <see cref="MatchCode.Compute"/> for a rule with that one condition and for a rule with that condition and a second one
/// (<c>other</c> = <c>"x"</c>), <c>null</c> when there is no code. The golden is
/// <c>tests/fixtures/duplicate-edge-golden/normalize.txt</c>, written by Task 1 on the SDK code; Task 2 routes the same cases (SDK
/// values and columns) through the test-side twin <see cref="MatchCodeSdk"/> into the model members, and the test only compares: a
/// code stored before the move is the code computed after it. A missing golden fails, it is never written.
/// </summary>
public sealed class MatchCodeGoldenTests
{
    private static readonly Guid Id = new("d0d0d0d0-0000-4000-8000-0000000000d1");

    /// <summary>
    /// The columns of <c>MatchCodeTests</c>, plus one of each kind the codes of a row meet. The owner lookup is a lookup with the
    /// targets <c>systemuser</c> and <c>team</c>: the SDK type has no public setter of <c>AttributeType</c>.
    /// </summary>
    private static readonly Dictionary<string, AttributeMetadata> Columns = new()
    {
        ["name"] = new StringAttributeMetadata { LogicalName = "name" },
        ["other"] = new StringAttributeMetadata { LogicalName = "other" },
        ["city"] = new StringAttributeMetadata { LogicalName = "city" },
        ["born"] = new DateTimeAttributeMetadata { LogicalName = "born" },
        ["amount"] = new DecimalAttributeMetadata { LogicalName = "amount" },
        ["whole"] = new DecimalAttributeMetadata { LogicalName = "whole", Precision = 0 },
        ["price"] = new MoneyAttributeMetadata { LogicalName = "price" },
        ["customer"] = new LookupAttributeMetadata(LookupFormat.None) { LogicalName = "customer", Targets = ["account", "contact"] },
        ["flag"] = new BooleanAttributeMetadata { LogicalName = "flag" },
        ["count"] = new IntegerAttributeMetadata { LogicalName = "count" },
        ["big"] = new BigIntAttributeMetadata { LogicalName = "big" },
        ["ratio"] = new DoubleAttributeMetadata { LogicalName = "ratio" },
        ["parent"] = new LookupAttributeMetadata(LookupFormat.None) { LogicalName = "parent", Targets = ["account"] },
        ["owner"] = new LookupAttributeMetadata(LookupFormat.None) { LogicalName = "owner", Targets = ["systemuser", "team"] },
        ["choice"] = new PicklistAttributeMetadata { LogicalName = "choice" },
        ["state"] = new StateAttributeMetadata { LogicalName = "state" },
        ["uid"] = new UniqueIdentifierAttributeMetadata { LogicalName = "uid" },
    };

    // ---- the members probed (S.2e4b Task 2: the model members, through the test-side twin) ------------------------------------

    private static string? Normalize(object? value, AttributeMetadata attribute, DuplicateRuleCondition condition, bool caseSensitive) =>
        MatchCodeSdk.Normalize(value, attribute, condition, caseSensitive);

    private static byte[]? Compute(PublishedRule rule, MatchSide side, Func<string, object?> value, Func<string, AttributeMetadata> attribute) =>
        MatchCodeSdk.Compute(rule, side, value, attribute);

    // ---- cases --------------------------------------------------------------------------------------------------------------

    private sealed record Case(string Name, string Column, object? Value, DuplicateOperator Operator = DuplicateOperator.ExactMatch,
        int? Param = null, bool CaseSensitive = false);

    private static IEnumerable<Case> Cases()
    {
        // Text.
        yield return new("text trimmed", "name", "  Ada Lovelace  ");
        yield return new("text case-sensitive", "name", "  Ada Lovelace  ", CaseSensitive: true);
        yield return new("text blank", "name", "   ");
        yield return new("text first 3", "name", "Lovelace", DuplicateOperator.SameFirstCharacters, 3);
        yield return new("text last 4", "name", "+1 555 0100", DuplicateOperator.SameLastCharacters, 4);
        yield return new("string[]", "name", new[] { "a", "b" });
        // Options.
        yield return new("OptionSetValue choice", "choice", new OptionSetValue(3));
        yield return new("OptionSetValue state", "state", new OptionSetValue(1));
        // Money and decimals.
        foreach (var amount in new[] { 1.23456m, 2.5m, -2.5m })
        {
            var text = amount.ToString(CultureInfo.InvariantCulture);
            yield return new($"Money {text} price", "price", new Money(amount));
            yield return new($"Money {text} whole", "whole", new Money(amount));
            yield return new($"Money {text} amount", "amount", new Money(amount));
            yield return new($"decimal {text} whole", "whole", amount);
        }
        // References and ids.
        foreach (var column in new[] { "customer", "parent", "owner" })
        {
            yield return new($"EntityReference without name {column}", column, new EntityReference("account", Id));
            yield return new($"EntityReference with name {column}", column, new EntityReference("account", Id) { Name = "Contoso" });
            yield return new($"bare Guid {column}", column, Id);
        }
        yield return new("bare Guid uid", "uid", Id);
        yield return new("bare Guid name", "name", Id);
        // Dates of each kind, 23:30 (the Local one is the same instant, so the file is the same in every time zone).
        var utc = new DateTime(2026, 11, 11, 23, 30, 0, DateTimeKind.Utc);
        var dates = new (string Kind, DateTime Value)[]
        {
            ("Utc", utc), ("Local", utc.ToLocalTime()), ("Unspecified", DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)),
        };
        foreach (var (kind, value) in dates)
        {
            yield return new($"DateTime {kind} Same Date", "born", value, DuplicateOperator.SameDate);
            yield return new($"DateTime {kind} Same Date and Time", "born", value, DuplicateOperator.SameDateAndTime);
        }
        // Scalars.
        yield return new("true", "flag", true);
        yield return new("false", "flag", false);
        yield return new("int", "count", 7);
        yield return new("long", "big", 9_000_000_000L);
        yield return new("double 0.1", "ratio", 0.1d);
        yield return new("null", "name", null);
    }

    /// <summary>Review Focus 1: every case through the model members gives <c>normalize.txt</c> byte for byte.</summary>
    [Fact]
    public void Twin_codes_equal_the_golden()
    {
        var file = new StringBuilder();
        foreach (var c in Cases())
        {
            var condition = new DuplicateRuleCondition(Id, c.Column, c.Column, c.Operator, c.Param, IgnoreBlank: false);
            var second = new DuplicateRuleCondition(Id, "other", "other", DuplicateOperator.ExactMatch, null, IgnoreBlank: false);
            var values = new Dictionary<string, object?> { [c.Column] = c.Value, ["other"] = "x" };
            file.Append(c.Name).Append(": ")
                .Append(Outcome(() => Normalize(c.Value, Columns[c.Column], condition, c.CaseSensitive) ?? "null")).Append(' ')
                .Append(Code(Rule(c.CaseSensitive, condition), values)).Append(' ')
                .Append(Code(Rule(c.CaseSensitive, condition, second), values)).Append('\n');
        }

        AssertGolden("normalize.txt", file.ToString());
    }

    private static PublishedRule Rule(bool caseSensitive, params DuplicateRuleCondition[] conditions) =>
        new(Id, "contact", "contact", caseSensitive, false, RuleStatus.Published, conditions);

    private static string Code(PublishedRule rule, Dictionary<string, object?> values) =>
        Outcome(() => Compute(rule, MatchSide.Base, name => values.GetValueOrDefault(name), name => Columns[name]) is { } code
            ? Convert.ToHexString(code)
            : "null");

    /// <summary>The text <paramref name="value"/> gives, or <c>fault {type} {status} "{message}"</c>.</summary>
    private static string Outcome(Func<string> value)
    {
        try
        {
            return value();
        }
        catch (XrmdFaultException ex)
        {
            return string.Create(CultureInfo.InvariantCulture, $"fault {ex.GetType().Name} {ex.HttpStatus} \"{ex.Message}\"");
        }
        catch (Exception ex)
        {
            return $"fault {ex.GetType().Name} \"{ex.Message}\"";
        }
    }

    // ---- golden file --------------------------------------------------------------------------------------------------------

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>Compares <paramref name="text"/> with <c>tests/fixtures/duplicate-edge-golden/{name}</c>; never writes it.</summary>
    private static void AssertGolden(string name, string text)
    {
        var path = Path.Combine(FindRepoRoot(), "tests", "fixtures", "duplicate-edge-golden", name);
        var actual = Encoding.UTF8.GetBytes(text);
        File.Exists(path).Should().BeTrue($"the golden {name} is Task 1's capture on the SDK code, never written here");
        Encoding.UTF8.GetString(File.ReadAllBytes(path)).Should().Be(text);
        File.ReadAllBytes(path).Should().Equal(actual);
    }
}
