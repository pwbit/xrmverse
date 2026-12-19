using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xrmd.Cli;
using Xrmd.Cli.Http;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The twin pin (S.2h3b, Decision 10(a)) of the CLI's table reader <c>DataTable</c> (<c>src/Xrmd.Cli/Commands/DataTable.cs</c>), written on
/// the code before it moves from the Microsoft SDK types onto xrmverse's model types, into <c>tests/fixtures/cli-data-twin/data-columns.txt</c>:
/// for every table of an organization on a database of its own, after a table <c>sd_all</c> with a column of every schema column type, an
/// activity table <c>sd_act</c> and a one-to-many relationship between them are created with the in-process CLI, what
/// <c>DataTable.LoadAsync</c> reads (entity set, primary id and name, party navigation), and for each attribute of the table's Web API
/// metadata whether the reader keeps it, its kind and properties, whether it is plain data and writable on create, each navigation of a
/// lookup, and each column the reader names as unsupported with the line <c>data export</c> and <c>dev seed</c> print for it. Every
/// member whose signature changes is found by reflection by its name and parameter count, and every property is read by its name, so the
/// test compiles and reads the same whichever metadata types the reader holds. A missing file is written once and the test fails; an
/// existing file is never rewritten. This is a twin pin of the CLI's code, not a golden of a stored or wire format.
/// </summary>
[Collection("xrmd")]
public sealed class CliDataTwinTests(XrmdFixture fx)
{
    private const string TwinDirectory = "cli-data-twin";

    /// <summary>The properties printed for every attribute the reader keeps, in this order (S.2h3b, Decision 10).</summary>
    private static readonly string[] Properties =
    [
        "LogicalName", "AttributeType", "IsValidForCreate", "IsValidForRead", "AttributeOf", "IsCustomAttribute", "SchemaName", "MaxLength",
        "MinValue", "MaxValue", "Precision", "Targets", "RequiredLevel.Value", "DisplayName.UserLocalizedLabel.Label", "OptionSet.Name",
        "OptionSet.Options[].Value",
    ];

    private static readonly Type DataTableType = typeof(CliApp).Assembly.GetType("Xrmd.Cli.Commands.DataTable", throwOnError: true)!;

    /// <summary>A member of <c>DataTable</c> by its name and parameter count; each has one of each count (S.2h3b, Decision 10).</summary>
    private static MethodInfo Member(string name, int parameters) =>
        DataTableType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)
            .Single(m => m.Name == name && m.GetParameters().Length == parameters);

    private static PropertyInfo Property(string name) => DataTableType.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)!;

    [Fact]
    public async Task Data_columns_are_todays()
    {
        // The members, found before any call whose failure is written into the pin.
        var load = Member("LoadAsync", 3);
        var find = Member("Find", 1);
        var isDataType = Member("IsDataType", 1);
        var isWritable = Member("IsWritable", 1);
        var navigation = Member("Navigation", 1);
        var targetNavigation = Member("Navigation", 2);
        var skipMessage = Member("SkipMessage", 4);
        var columnsProperty = Property("Columns");
        var unsupportedProperty = Property("Unsupported");
        var lookupType = navigation.GetParameters()[0].ParameterType;

        await using var app = fx.WithOwnDatabase(_ => { });
        var configDir = Path.Combine(Path.GetTempPath(), "xrmd-cli-datatwin", Guid.NewGuid().ToString("N"));
        try
        {
            async Task Cli(params string[] args)
            {
                var output = new StringWriter();
                var error = new StringWriter();
                var env = new CliEnvironment(output, error, new StringReader(""), false, app.Server.CreateHandler(), configDir, new NoProcess(), TimeProvider.System)
                {
                    GetEnvironmentVariable = name => name == "XRMD_DEV_SIGNING_KEY" ? DevTokenFactory.SigningKey : null,
                };
                var exit = await CliApp.RunAsync(args, env);
                Assert.True(exit == 0, $"xrmd {string.Join(' ', args)}: exit {exit}\n{output}{error}");
            }

            var client = new XrmdClient(new HttpClient(app.Server.CreateHandler()), new Uri(fx.BaseUrl),
                _ => Task.FromResult(DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl)));

            await Cli("auth", "login", "--url", fx.BaseUrl, "--mode", "dev", "--object-id", fx.AdminObjectId.ToString());
            await CreateCorpusAsync(Cli, client);

            var text = new StringBuilder();
            var tables = (await client.GetAllPagesAsync("EntityDefinitions?$select=LogicalName"))
                .Select(t => t.GetProperty("LogicalName").GetString()!).Order(StringComparer.Ordinal).ToList();
            foreach (var table in tables)
            {
                text.Append("table ").Append(table).Append('\n');
                Task loading;
                try
                {
                    loading = (Task)Call(load, null, client, table, CancellationToken.None)!;
                    await loading;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    text.Append("  throws ").Append(ex.GetType().Name).Append(": ").Append(ex.Message).Append('\n');
                    continue;
                }
                var dataTable = loading.GetType().GetProperty("Result")!.GetValue(loading)!;
                foreach (var name in new[] { "EntitySet", "PrimaryId", "PrimaryName", "PartyNavigation" })
                    text.Append("  ").Append(name).Append(' ').Append(Value(Property(name).GetValue(dataTable))).Append('\n');

                var columns = ((IEnumerable)columnsProperty.GetValue(dataTable)!).Cast<object>().ToList();
                text.Append("  Columns ").Append(string.Join(", ", columns.Select(c => (string?)Read(c, "LogicalName") ?? "null"))).Append('\n');
                var attributes = await client.GetAllPagesAsync($"EntityDefinitions(LogicalName='{table}')/Attributes");
                foreach (var attribute in attributes.OrderBy(a => Str(a, "LogicalName"), StringComparer.Ordinal))
                {
                    var logicalName = Str(attribute, "LogicalName");
                    text.Append("  ").Append(logicalName ?? "null").Append(' ').Append(Str(attribute, "@odata.type") ?? "null");
                    var column = logicalName is null ? null : find.Invoke(dataTable, [logicalName]);
                    if (column is null)
                    {
                        text.Append(" | not read\n");
                        continue;
                    }
                    text.Append(" | read ").Append(Kind(column.GetType()));
                    foreach (var property in Properties)
                        if (TryRead(column, property, out var read))
                            text.Append(" | ").Append(property).Append(' ').Append(Value(read));
                    text.Append(" | IsDataType ").Append(Value(Call(isDataType, null, column)));
                    text.Append(" | IsWritable ").Append(Value(Call(isWritable, dataTable, column))).Append('\n');
                    if (!lookupType.IsInstanceOfType(column)) continue;
                    text.Append("    Navigation ").Append(Called(() => Call(navigation, dataTable, column))).Append('\n');
                    foreach (var target in Strings(Read(column, "Targets")))
                        text.Append("    Navigation ").Append(target).Append(' ').Append(Called(() => Call(targetNavigation, dataTable, column, target))).Append('\n');
                }
                var unsupported = (IReadOnlyDictionary<string, string>)unsupportedProperty.GetValue(dataTable)!;
                foreach (var (column, type) in unsupported.OrderBy(u => u.Key, StringComparer.Ordinal))
                {
                    text.Append("  unsupported ").Append(column).Append(' ').Append(type).Append('\n');
                    text.Append("    data export: ").Append((string)Call(skipMessage, dataTable, column, type, "data export", "not exported")!).Append('\n');
                    text.Append("    dev seed: ").Append((string)Call(skipMessage, dataTable, column, type, "dev seed", "not seeded")!).Append('\n');
                }
            }
            AssertTwin("data-columns.txt", Normalized(text.ToString()));
        }
        finally
        {
            if (Directory.Exists(configDir)) Directory.Delete(configDir, recursive: true);
        }
    }

    /// <summary>
    /// The corpus (S.2h3b, Decision 10(a)): the publisher of the prefix <c>sd</c>, a global choice, a table <c>sd_all</c> with one column of
    /// each schema column type (a string with a short maximum length, a lookup to <c>account</c>, a customer, a global choice and a
    /// multi-select on it, a file, an image) and a local choice (through the Web API: the CLI adds choices bound to a global choice only),
    /// an activity table <c>sd_act</c> and a one-to-many relationship from it to <c>sd_all</c>.
    /// </summary>
    private static async Task CreateCorpusAsync(Func<string[], Task> cli, XrmdClient client)
    {
        await cli(["publisher", "create", "--unique-name", "sdtwin", "--prefix", "sd", "--option-value-prefix", "10301"]);
        await cli(["table", "create", "sd_all", "--label", "All", "--plural-label", "Alls"]);
        await cli(["table", "choice", "add", "sd_level", "--label", "Level", "--options", "Low=103010000,High=103010001"]);
        foreach (var args in new[]
                 {
                     new[] { "sd_text", "--type", "string", "--max-length", "8", "--label", "Text" },
                     ["sd_memo", "--type", "memo", "--label", "Memo"],
                     ["sd_int", "--type", "int"],
                     ["sd_dec", "--type", "decimal", "--label", "Decimal"],
                     ["sd_money", "--type", "money", "--label", "Money"],
                     ["sd_flag", "--type", "bool", "--label", "Flag"],
                     ["sd_when", "--type", "datetime", "--label", "When"],
                     ["sd_choice", "--type", "choice", "--choice", "sd_level", "--label", "Choice"],
                     ["sd_choices", "--type", "choices", "--choice", "sd_level", "--label", "Choices"],
                     ["sd_accountid", "--type", "lookup", "--target", "account", "--label", "Account"],
                     ["sd_customerid", "--type", "customer", "--label", "Customer"],
                     ["sd_file", "--type", "file", "--label", "File"],
                     ["sd_image", "--type", "image", "--label", "Image"],
                 })
            await cli(["table", "column", "add", "sd_all", .. args]);
        await client.SendJsonAsync(HttpMethod.Post, "EntityDefinitions(LogicalName='sd_all')/Attributes", JsonDocument.Parse("""
            {"@odata.type":"Microsoft.Dynamics.CRM.PicklistAttributeMetadata","AttributeType":"Picklist","AttributeTypeName":{"Value":"PicklistType"},
             "LogicalName":"sd_local","SchemaName":"sd_local",
             "DisplayName":{"LocalizedLabels":[{"Label":"Local","LanguageCode":1033}],"UserLocalizedLabel":{"Label":"Local","LanguageCode":1033}},
             "OptionSet":{"IsGlobal":false,"OptionSetType":"Picklist","Options":[
               {"Value":103010100,"Label":{"LocalizedLabels":[{"Label":"One","LanguageCode":1033}],"UserLocalizedLabel":{"Label":"One","LanguageCode":1033}}},
               {"Value":103010101,"Label":{"LocalizedLabels":[{"Label":"Two","LanguageCode":1033}],"UserLocalizedLabel":{"Label":"Two","LanguageCode":1033}}}]}}
            """).RootElement);
        await cli(["table", "create", "sd_act", "--label", "Act", "--plural-label", "Acts", "--activity"]);
        await cli(["table", "relationship", "add", "sd_act", "--to", "sd_all"]);
    }

    // ---- the printer ------------------------------------------------------------------------------------------------------------------

    /// <summary>The <c>[WireType]</c> name of a model type, the type name of any other one (equal for every type the reader reads).</summary>
    private static string Kind(Type type) =>
        type.GetCustomAttributes().FirstOrDefault(a => a.GetType().Name == "WireTypeAttribute") is { } wire
            ? (string)wire.GetType().GetProperty("Name")!.GetValue(wire)!
            : type.Name;

    /// <summary>
    /// The value of a property path read by name: <c>A.B</c> reads <c>B</c> of <c>A</c> (null when <c>A</c> is null); <c>A[].B</c> reads
    /// <c>B</c> of each item of the list <c>A</c>. False when a step names no property of the value it reads (the line is left out).
    /// </summary>
    private static bool TryRead(object? value, string path, out object? result)
    {
        result = null;
        foreach (var step in path.Split('.'))
        {
            if (value is null) return true;
            if (value is IEnumerable items and not string)
            {
                var read = new List<object?>();
                foreach (var item in items)
                {
                    if (item?.GetType().GetProperty(step) is not { } itemProperty) return false;
                    read.Add(itemProperty.GetValue(item));
                }
                value = read;
                continue;
            }
            if (value.GetType().GetProperty(step.TrimEnd('[', ']')) is not { } property) return false;
            value = property.GetValue(value);
            if (step.EndsWith("[]", StringComparison.Ordinal) && value is not null and not IEnumerable) return false;
        }
        result = value;
        return true;
    }

    private static object? Read(object? value, string path) =>
        TryRead(value, path, out var result) ? result : throw new InvalidOperationException($"No property path {path} on {value?.GetType().Name}.");

    private static IEnumerable<string> Strings(object? value) => value is IEnumerable items ? items.Cast<string>() : [];

    /// <summary>
    /// A value with its kind: a string as <c>String</c> and its JSON text, a number or flag as its CLR type and invariant text, an enum as its
    /// member name (the member names of the two type codes are equal), a list as its items.
    /// </summary>
    private static string Value(object? value) => value switch
    {
        null => "null",
        string s => "String " + JsonSerializer.Serialize(s),
        Enum e => e.ToString(),
        bool b => "Boolean " + (b ? "true" : "false"),
        IFormattable f => value.GetType().Name + " " + f.ToString(null, CultureInfo.InvariantCulture),
        IEnumerable items => "[" + string.Join(", ", items.Cast<object?>().Select(Value)) + "]",
        _ => throw new InvalidOperationException($"No text for a {value.GetType().Name}."),
    };

    /// <summary>What a call returns, or the type and text of what it throws.</summary>
    private static string Called(Func<object?> call)
    {
        try
        {
            return Value(call());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "throws " + ex.GetType().Name + ": " + ex.Message;
        }
    }

    /// <summary>Invokes a member, rethrowing what it throws.</summary>
    private static object? Call(MethodInfo member, object? target, params object?[] arguments)
    {
        try
        {
            return member.Invoke(target, arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }

    private static string? Str(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary><paramref name="text"/> with the empty id <c>{empty}</c> and any other id <c>{new}</c>.</summary>
    private static string Normalized(string text) =>
        Regex.Replace(text, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
            m => Guid.Parse(m.Value) == Guid.Empty ? "{empty}" : "{new}");

    private static void AssertTwin(string name, string text) => CoreDump.AssertGolden(name, text, TwinDirectory);

    private sealed class NoProcess : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No process may run.");
    }
}
