using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Query.Sql;

namespace Xrmd.Query.Tests;

/// <summary>
/// The twin pin (S.2i1, Decision 10(c)) of the condition values an SDK caller's query hands the compiler, written on the code before
/// the SDK arm of the condition values goes, into <c>tests/fixtures/metadata-query-security-twin/sdk-condition-values.txt</c>: for a
/// condition on each column type of <c>pb_project</c> holding each SDK value type, a collection of them and each primitive, with
/// the operators <c>Equal</c>, <c>In</c>, <c>Between</c> and <c>NotNull</c>, the query read by <see cref="QueryExpressionReader"/>
/// and compiled by <see cref="SqlQueryCompiler"/> (SQL Server dialect, <see cref="TestMetadata"/>): the SQL text and every
/// parameter (name, CLR type, invariant value), or the exception's type and text; then a <c>QueryByAttribute</c> with each value. A
/// missing file is written once and the test fails; an existing file is never rewritten. This is a twin pin of the reader and the
/// compiler, not a golden of a stored or wire format.
/// </summary>
public sealed class MetadataQuerySecurityTwinTests
{
    private const string TwinDirectory = "metadata-query-security-twin";

    private static readonly QueryContext Context = new(
        new Guid("5a000000-0000-0000-0000-000000000001"), new Guid("5a000000-0000-0000-0000-000000000002"),
        new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc));

    private static readonly Guid Id1 = new("5a000000-0000-0000-0000-0000000000a1"), Id2 = new("5a000000-0000-0000-0000-0000000000a2");
    private static readonly DateTime When = new(2026, 12, 19, 8, 30, 0, DateTimeKind.Utc);

    /// <summary>One column of each type the compiler coerces to, on <c>pb_project</c>.</summary>
    private static readonly string[] Columns =
        ["pb_budget", "pb_count", "pb_customerid", "pb_flag", "pb_name", "pb_priority", "pb_projectid", "pb_ratio", "pb_startdate"];

    /// <summary>
    /// The condition values (S.2i1, Decision 10(c)), each with a fixed name: the SDK value types, their collections (the mirror converts
    /// an <c>object[]</c> but not a <c>List&lt;object&gt;</c>), a null inside an array, a nested array, and each primitive.
    /// </summary>
    private static IEnumerable<(string Name, object? Value)> Values()
    {
        yield return ("Money", new Money(12.5m));
        yield return ("OptionSetValue", new OptionSetValue(2));
        yield return ("EntityReference", new EntityReference("systemuser", Id1));
        yield return ("OptionSetValueCollection", new OptionSetValueCollection { new OptionSetValue(1), new OptionSetValue(3) });
        yield return ("object[] mixed", new object?[] { new Money(1m), new OptionSetValue(2), new EntityReference("systemuser", Id2), 7, "x" });
        yield return ("object[] with null", new object?[] { new Money(1m), null });
        yield return ("object[] nested", new object?[] { new object?[] { new Money(3m) }, 4 });
        yield return ("List<object>", new List<object> { new Money(1m), new OptionSetValue(2), new EntityReference("systemuser", Id2) });
        yield return ("null", null);
        yield return ("string", "42");
        yield return ("int", 42);
        yield return ("decimal", 42.5m);
        yield return ("Guid", Id1);
        yield return ("DateTime", When);
        yield return ("bool", true);
    }

    private static readonly ConditionOperator[] Operators =
        [ConditionOperator.Equal, ConditionOperator.In, ConditionOperator.Between, ConditionOperator.NotNull];

    [Fact]
    public void Sdk_condition_values_are_todays()
    {
        var text = new StringBuilder();
        foreach (var column in Columns)
        foreach (var op in Operators)
        foreach (var (name, value) in Values())
        {
            var condition = new ConditionExpression { AttributeName = column, Operator = op };
            // Equal and NotNull: the value alone; In and Between: the value twice.
            condition.Values.Add(value);
            if (op is ConditionOperator.In or ConditionOperator.Between) condition.Values.Add(value);
            var query = new QueryExpression("pb_project") { ColumnSet = new ColumnSet("pb_name") };
            query.Criteria.Conditions.Add(condition);
            text.Append("=== QueryExpression ").Append(column).Append(' ').Append(op).Append(' ').Append(name).Append(" ===\n");
            Outcome(text, () => Compile(QueryExpressionReaderSdk.Read(query)));

            // An array given to In as its values, one by one (as the SDK's AddCondition with a params array spreads it).
            if (op is not ConditionOperator.In || value is not object?[] array) continue;
            var spread = new ConditionExpression { AttributeName = column, Operator = op };
            spread.Values.AddRange(array);
            var spreadQuery = new QueryExpression("pb_project") { ColumnSet = new ColumnSet("pb_name") };
            spreadQuery.Criteria.Conditions.Add(spread);
            text.Append("=== QueryExpression ").Append(column).Append(" In spread ").Append(name).Append(" ===\n");
            Outcome(text, () => Compile(QueryExpressionReaderSdk.Read(spreadQuery)));
        }

        foreach (var column in Columns)
        foreach (var (name, value) in Values())
        {
            var query = new QueryByAttribute("pb_project") { ColumnSet = new ColumnSet("pb_name") };
            query.AddAttributeValue(column, value);
            text.Append("=== QueryByAttribute ").Append(column).Append(' ').Append(name).Append(" ===\n");
            Outcome(text, () => Compile(QueryExpressionReaderSdk.Read(query)));
        }

        AssertTwin("sdk-condition-values.txt", text.ToString());
    }

    private static CompiledQuery Compile(Xrmd.Query.Model.QueryModel model) =>
        new SqlQueryCompiler(TestMetadata.Instance, TestMetadata.Dialect).Compile(model, Context);

    /// <summary>The SQL and parameters of <paramref name="compile"/>, or the exception's type and text.</summary>
    private static void Outcome(StringBuilder text, Func<CompiledQuery> compile)
    {
        CompiledQuery compiled;
        try
        {
            compiled = compile();
        }
        catch (Exception ex)
        {
            text.Append("throws ").Append(ex.GetType().FullName).Append(": ").Append(ex.Message.ReplaceLineEndings("\n")).Append('\n');
            return;
        }

        text.Append(compiled.Sql.ReplaceLineEndings("\n")).Append('\n');
        foreach (var p in compiled.Parameters.OrderBy(p => p.ParameterName, StringComparer.Ordinal))
            text.Append(Parameter(p)).Append('\n');
    }

    private static string Parameter(DbParameter p) =>
        $"{p.ParameterName} {p.DbType} {Kind(p.Value)} {Invariant(p.Value)}";

    private static string Kind(object? value) => value is null ? "null" : value.GetType().FullName!;

    private static string Invariant(object? value) => value switch
    {
        null => "null",
        DBNull => "DBNull",
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture) + " " + d.Kind,
        string s => "\"" + s + "\"",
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
