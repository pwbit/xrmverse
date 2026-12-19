using System.Collections;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Records;
using Xrmd.Pipeline.CustomApis;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Pipeline.Tests;

/// <summary>
/// The twin pin (S.2i1, Decision 10(d)) of the custom API type checks, written on the code before the SDK type table moves into the
/// validator, into <c>tests/fixtures/metadata-query-security-twin/custom-api-types.txt</c>: for each <see cref="CustomApiType"/> value
/// 0–12 and 13, <see cref="CustomApiValidator.Describe"/>; <see cref="CustomApiValidator.Fits"/> of a field of that type with a sample
/// of every SDK and model value type; <c>CustomApiValidator.Complete</c> of an API declaring one response property of that type with
/// each sample (and an undeclared key): the fault's code and text, or the dropped keys and the output values; then the defaults of an
/// API declaring one property of each type and given none. Each answer is printed with its kind (CLR type) and invariant text, or as
/// the exception's type and text. A missing file is written once and the test fails; an existing file is never rewritten. This is a
/// twin pin of the validator, not a golden of a stored or wire format.
/// </summary>
public sealed class MetadataQuerySecurityTwinTests
{
    private const string TwinDirectory = "metadata-query-security-twin";
    private const string Property = "sx_value", Undeclared = "sx_extra";

    private static readonly Guid Id1 = new("5b000000-0000-0000-0000-0000000000a1"), Id2 = new("5b000000-0000-0000-0000-0000000000a2");
    private static readonly DateTime When = new(2026, 12, 19, 8, 30, 0, DateTimeKind.Utc);

    /// <summary>A sample of every SDK and model value type and primitive a property may be given, with a fixed name, and null.</summary>
    private static IEnumerable<(string Name, Func<object?> Value)> Samples()
    {
        yield return ("null", () => null);
        yield return ("bool", () => true);
        yield return ("DateTime", () => When);
        yield return ("decimal", () => 1.5m);
        yield return ("double", () => 1.5d);
        yield return ("float", () => 1.5f);
        yield return ("int", () => 7);
        yield return ("long", () => 7L);
        yield return ("string", () => "text");
        yield return ("string[]", () => new[] { "a", "b" });
        yield return ("Guid", () => Id1);
        yield return ("Entity", () => new Entity("account", Id1));
        yield return ("EntityCollection", () => new EntityCollection([new Entity("account", Id1)]) { EntityName = "account" });
        yield return ("EntityReference", () => new EntityReference("account", Id2));
        yield return ("Money", () => new Money(3m));
        yield return ("OptionSetValue", () => new OptionSetValue(1));
        yield return ("OptionSetValueCollection", () => new OptionSetValueCollection { new OptionSetValue(1) });
        yield return ("Record", () => new Record("account", Id1));
        yield return ("RecordCollection", () => new RecordCollection { EntityName = "account", Records = { new Record("account", Id1) } });
        yield return ("RecordReference", () => new RecordReference { LogicalName = "account", Id = Id2 });
        yield return ("MoneyValue", () => new MoneyValue(3m));
        yield return ("ChoiceValue", () => new ChoiceValue(1));
        yield return ("ChoiceValues", () => new ChoiceValues { new ChoiceValue(1) });
    }

    private static readonly CustomApiType[] Types = [.. Enumerable.Range(0, 14).Select(i => (CustomApiType)i)];

    private static CustomApiDefinition Api(params CustomApiField[] responses) =>
        new(new Guid("5b000000-0000-0000-0000-000000000001"), "sx_Twin", 0, null, false, false, 2, null, null, [], responses);

    [Fact]
    public void Custom_api_types_are_todays()
    {
        var text = new StringBuilder();
        foreach (var type in Types)
        {
            text.Append("=== ").Append((int)type).Append(' ').Append(type).Append(" ===\n");
            text.Append("Describe: ").Append(Outcome(() => CustomApiValidator.Describe(type))).Append('\n');
            var field = new CustomApiField(Property, type, null, IsOptional: false);
            foreach (var (name, sample) in Samples())
                text.Append("Fits ").Append(name).Append(": ").Append(Outcome(() => CustomApiValidator.Fits(field, sample()!))).Append('\n');
            foreach (var (name, sample) in Samples())
            {
                var outputs = new ParameterCollection { [Property] = sample(), [Undeclared] = 1 };
                text.Append("Complete ").Append(name).Append(": ");
                Complete(text, Api(field), outputs);
            }
        }

        text.Append("=== defaults of every type ===\n");
        Complete(text, Api([.. Types.Take(13).Select(t => new CustomApiField($"sx_{(int)t:D2}", t, null, IsOptional: false))]), []);

        AssertTwin("custom-api-types.txt", text.ToString());
    }

    /// <summary><c>Complete</c>'s fault, or the keys it dropped and the outputs it left, by key.</summary>
    private static void Complete(StringBuilder text, CustomApiDefinition api, ParameterCollection outputs)
    {
        IReadOnlyList<string> dropped;
        try
        {
            dropped = CustomApiValidator.Complete(api, outputs);
        }
        catch (Exception ex)
        {
            text.Append(Thrown(ex)).Append('\n');
            return;
        }

        text.Append("dropped [").Append(string.Join(", ", dropped)).Append("]\n");
        foreach (var key in outputs.Keys.OrderBy(k => k, StringComparer.Ordinal))
            text.Append("  ").Append(key).Append(" = ").Append(Value(outputs[key])).Append('\n');
    }

    private static string Outcome(Func<object> act)
    {
        try
        {
            return Value(act());
        }
        catch (Exception ex)
        {
            return Thrown(ex);
        }
    }

    private static string Thrown(Exception ex) => (ex switch
    {
        XrmdFaultException f => $"throws {ex.GetType().FullName} {f.HttpStatus} 0x{f.ErrorCode:x8}: {ex.Message}",
        ArgumentException a => $"throws {ex.GetType().FullName} ({a.ParamName}): {ex.Message}",
        _ => $"throws {ex.GetType().FullName}: {ex.Message}",
    }).ReplaceLineEndings("\n");

    /// <summary>A value with its kind (CLR type) and invariant text.</summary>
    private static string Value(object? value) => value is null ? "null" : value.GetType().FullName + " " + Invariant(value);

    private static string Invariant(object? value) => value switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture) + " " + d.Kind,
        Entity e => $"{e.LogicalName} {e.Id}",
        EntityReference r => $"{r.LogicalName} {r.Id}",
        EntityCollection c => $"{c.EntityName} [{string.Join(", ", c.Entities.Select(Invariant))}]",
        Money m => m.Value.ToString(CultureInfo.InvariantCulture),
        OptionSetValue o => o.Value.ToString(CultureInfo.InvariantCulture),
        Record r => $"{r.LogicalName} {r.Id}",
        RecordReference r => $"{r.LogicalName} {r.Id}",
        RecordCollection c => $"{c.EntityName} [{string.Join(", ", c.Records.Select(Invariant))}]",
        MoneyValue m => m.Value.ToString(CultureInfo.InvariantCulture),
        ChoiceValue c => c.Value.ToString(CultureInfo.InvariantCulture),
        IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(Invariant)) + "]",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    // ==== the pin file ==============================================================================================================

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>
    /// Compares <paramref name="text"/> with <c>tests/fixtures/metadata-query-security-twin/{name}</c>: a missing file is written once and
    /// the test fails; an existing file is never rewritten (the rule of <c>CoreDump.AssertGolden</c>).
    /// </summary>
    private static void AssertTwin(string name, string text)
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "fixtures", TwinDirectory, name);
        var actual = Encoding.UTF8.GetBytes(text);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(actual);
            Assert.Fail($"twin pin {name} written, review and commit");
        }

        Encoding.UTF8.GetString(File.ReadAllBytes(path)).Should().Be(text);
        File.ReadAllBytes(path).Should().Equal(actual);
    }
}
