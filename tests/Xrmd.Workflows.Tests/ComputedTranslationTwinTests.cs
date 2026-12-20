using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Storage.SqlServer;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Model.Metadata;
using Xrmd.Query.Tests;
using Xrmd.Workflows.Calculated;
using Xrmd.Workflows.Formula;
using Xrmd.Workflows.Rollup;
using Xrmd.Workflows.Xaml;
using CalcTests = Xrmd.Workflows.Tests.CalculatedTranslatorTests;
using FxTests = Xrmd.Workflows.Tests.FormulaTranslatorTests;
using RollTests = Xrmd.Workflows.Tests.RollupTranslatorTests;
using SizeTests = Xrmd.Workflows.Tests.FormulaSqlSizeTests;

namespace Xrmd.Workflows.Tests;

/// <summary>
/// The twin pin of the calculated, formula and rollup translations (S.2h1a, Decision 6): what <see cref="CalculatedColumns"/>,
/// <see cref="RollupColumnsService"/>, <see cref="FormulaTranslator"/> and <see cref="CalculatedTranslator"/> answer for a corpus of definitions, written once to
/// <c>tests/fixtures/computed-translation-twin/translations.txt</c> and compared on every later run. Each case is built as SDK metadata
/// with the builders of the translator tests, converted once to model objects, and handed to the translator by reflection: the public
/// member whose first parameter takes a <see cref="TableDefinition"/> when there is one, else the SDK member with the SDK form of each
/// model object (S.2h1a, Decision 6). So the test compiles and reads the same whichever types the translators take.
/// </summary>
[Collection(nameof(FormulaSqlSizeTests))]
public sealed class ComputedTranslationTwinTests
{
    private const string TwinDirectory = "computed-translation-twin";
    private const string TwinName = "translations.txt";

    // ---- the two pins --------------------------------------------------------------------------------------------------

    [Fact]
    public void Translations_are_todays()
    {
        var text = new StringBuilder();
        foreach (var @case in Corpus())
        {
            var models = Models.Of(@case.Build());
            text.Append(@case.Name).Append(": ").Append(Outcome(() => Dispatch(@case.Call, models))).Append('\n');
        }
        AssertTwin(text.ToString());
    }

    [Fact]
    public void Translations_leave_the_definitions_as_they_were()
    {
        var changed = new List<string>();
        foreach (var @case in Corpus())
        {
            var models = Models.Of(@case.Build());
            var before = models.Json();
            try
            {
                Dispatch(@case.Call, models);
            }
            catch (Exception)
            {
                // A refusal leaves the definitions as they were too.
            }
            var after = models.Json();
            for (var i = 0; i < before.Count; i++)
                if (before[i] != after[i])
                    changed.Add($"{@case.Name}: {before[i][..Math.Min(80, before[i].Length)]}");
        }
        changed.Should().BeEmpty("a translation never changes the table, column or relationship it is given");
    }

    /// <summary>
    /// The three static translators on the model (S.2h1a, Decision 3): the parameters, return types, fields and properties of
    /// <see cref="CalculatedTranslator"/>, <see cref="FormulaTranslator"/> and <see cref="RollupTranslator"/> and of their nested types,
    /// compiler-generated ones included, name no type of an SDK namespace, generic arguments included; and their source files use no
    /// SDK namespace outside comments and string literals (the rule of <c>SdkUsageTests</c>).
    /// </summary>
    [Fact]
    public void Translators_name_no_sdk_type()
    {
        var found = new List<string>();
        foreach (var type in new[] { typeof(CalculatedTranslator), typeof(FormulaTranslator), typeof(RollupTranslator) })
            found.AddRange(SdkTypesNamedBy(type));
        foreach (var file in new[] { "Calculated/CalculatedTranslator.cs", "Formula/FormulaTranslator.cs", "Rollup/RollupTranslator.cs" })
        {
            var code = WithoutComments(File.ReadAllText(Path.Combine(RepoRoot(), "src", "Xrmd.Workflows", file)));
            if (code.Contains("Microsoft.Xrm", StringComparison.Ordinal) || code.Contains("Microsoft.Crm", StringComparison.Ordinal))
                found.Add($"{file}: uses an SDK namespace");
        }
        found.Should().BeEmpty();
    }

    /// <summary>
    /// The translator interfaces and their services on the model (S.2h1a, Decisions 2, 4): <see cref="CalculatedColumns"/>,
    /// <see cref="RollupColumnsService"/>, <see cref="IComputedColumns"/> and <see cref="IRollupColumns"/> (members and nested types)
    /// name no SDK type; the source files of the services, the translators and the interfaces use no SDK namespace outside comments
    /// and string literals; and the two SDK call shims are gone.
    /// </summary>
    [Fact]
    public void Services_name_no_sdk_type()
    {
        var found = new List<string>();
        foreach (var type in new[] { typeof(CalculatedColumns), typeof(RollupColumnsService), typeof(IComputedColumns), typeof(IRollupColumns) })
            found.AddRange(SdkTypesNamedBy(type));
        var root = RepoRoot();
        var files = new[] { "Calculated", "Formula", "Rollup" }
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(root, "src", "Xrmd.Workflows", d), "*.cs", SearchOption.AllDirectories))
            .Concat(new[] { "IComputedColumns.cs", "IRollupColumns.cs" }.Select(f => Path.Combine(root, "src", "Xrmd.Metadata", "Computed", f)))
            .ToList();
        foreach (var file in files)
        {
            if (!File.Exists(file))
            {
                found.Add($"{Path.GetRelativePath(root, file)}: does not exist");
                continue;
            }
            var code = WithoutComments(File.ReadAllText(file));
            if (code.Contains("Microsoft.Xrm", StringComparison.Ordinal) || code.Contains("Microsoft.Crm", StringComparison.Ordinal)
                || code.Contains("Microsoft.PowerPlatform.Dataverse", StringComparison.Ordinal))
                found.Add($"{Path.GetRelativePath(root, file)}: uses an SDK namespace");
        }
        foreach (var shim in new[] { "src/Xrmd.Metadata/Sdk/SdkComputedCalls.cs", "src/Xrmd.Query/Sdk/SdkQueryCallbacks.cs" })
            if (File.Exists(Path.Combine(root, shim)))
                found.Add($"{shim}: exists");
        found.Should().BeEmpty();
    }

    /// <summary>The members of <paramref name="type"/> and of its nested types (compiler-generated included) that name an SDK type.</summary>
    private static List<string> SdkTypesNamedBy(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var types = new List<(string Member, Type Type)>();
        void Read(Type t)
        {
            var name = t.Name;
            types.AddRange(t.GetFields(all).Select(f => ($"{name}.{f.Name}", f.FieldType)));
            types.AddRange(t.GetProperties(all).Select(p => ($"{name}.{p.Name}", p.PropertyType)));
            types.AddRange(t.GetConstructors(all).SelectMany(c => c.GetParameters().Select(p => ($"{name}({p.Name})", p.ParameterType))));
            foreach (var method in t.GetMethods(all))
            {
                types.Add(($"{name}.{method.Name}", method.ReturnType));
                types.AddRange(method.GetParameters().Select(p => ($"{name}.{method.Name}({p.Name})", p.ParameterType)));
            }
            foreach (var nested in t.GetNestedTypes(all)) Read(nested);
        }
        Read(type);
        return [.. types.Where(t => IsSdk(t.Type)).Select(t => $"{t.Member}: {t.Type}")];

        static bool IsSdk(Type t) =>
            (t.Namespace is { } ns && (ns.StartsWith("Microsoft.Xrm.Sdk", StringComparison.Ordinal) || ns.StartsWith("Microsoft.Crm.Sdk", StringComparison.Ordinal)))
            || (t.HasElementType && IsSdk(t.GetElementType()!))
            || (t.IsGenericType && !t.IsGenericTypeDefinition && t.GetGenericArguments().Any(IsSdk));
    }

    /// <summary>
    /// <paramref name="text"/> with every <c>//</c> (also <c>///</c>) and <c>/* */</c> comment and every string and character literal
    /// blanked out, line breaks kept (the rule of <c>SdkUsageTests</c>).
    /// </summary>
    private static string WithoutComments(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
            }
            else if (c == '/' && next == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 2;
                Blank(result, text, i, end);
                i = end;
            }
            else if (c == '"')
            {
                var start = i;
                var quotes = 0;
                while (i + quotes < text.Length && text[i + quotes] == '"') quotes++;
                if (quotes >= 3)
                {
                    var end = text.IndexOf(new string('"', quotes), i + quotes, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + quotes;
                }
                else
                {
                    var verbatim = false;
                    for (var k = i - 1; k >= 0 && text[k] is '$' or '@'; k--) verbatim |= text[k] == '@';
                    i++;
                    while (i < text.Length)
                    {
                        if (verbatim && text[i] == '"' && i + 1 < text.Length && text[i + 1] == '"') { i += 2; continue; }
                        if (!verbatim && text[i] == '\\') { i += 2; continue; }
                        if (text[i] == '"' || !verbatim && text[i] == '\n') { i++; break; }
                        i++;
                    }
                    i = Math.Min(i, text.Length);
                }
                Blank(result, text, start, i);
            }
            else if (c == '\'')
            {
                var start = i++;
                while (i < text.Length && text[i] != '\'' && text[i] != '\n') i += text[i] == '\\' ? 2 : 1;
                i = Math.Min(i + 1, text.Length);
                Blank(result, text, start, i);
            }
            else
            {
                result.Append(c);
                i++;
            }
        }
        return result.ToString();

        static void Blank(StringBuilder result, string text, int start, int end)
        {
            result.Append(' ');
            foreach (var ch in text.AsSpan(start, end - start)) if (ch == '\n') result.Append('\n');
        }
    }

    // ---- a case --------------------------------------------------------------------------------------------------------

    /// <summary>The member a case calls.</summary>
    private enum Call { Translate, Check, Rollup, FormulaStatic, CalculatedStatic }

    /// <summary>A case: its name (<c>{group} {case}</c>), the member it calls and how its SDK metadata is built (afresh for each pin).</summary>
    private sealed record Case(string Name, Call Call, Func<Setup> Build);

    /// <summary>
    /// The SDK metadata of a case: its tables, the table and column translated (<paramref name="Standalone"/>: a column that is not
    /// one of the table's), the relationships a rollup finds (by SchemaName, in any case) and the definition text of a static call
    /// (the formula of <see cref="FormulaTranslator"/>, the XAML of <see cref="CalculatedTranslator"/>).
    /// </summary>
    private sealed record Setup(IReadOnlyList<EntityMetadata> Tables, string Table, string Column,
        AttributeMetadata? Standalone = null, IReadOnlyList<OneToManyRelationshipMetadata>? Relationships = null, string? Formula = null);

    /// <summary>The model objects of a case: one per SDK table and relationship, the column at its position.</summary>
    private sealed class Models
    {
        public required List<TableDefinition> Tables { get; init; }
        public required TableDefinition Table { get; init; }
        public required ColumnDefinition Column { get; init; }
        public ColumnDefinition? Standalone { get; init; }
        public required List<OneToManyRelationship> Relationships { get; init; }
        public string? Formula { get; init; }

        public TableDefinition? Find(string name) => Tables.FirstOrDefault(t => t.LogicalName == name);

        public OneToManyRelationship? Relationship(string name) =>
            Relationships.FirstOrDefault(r => string.Equals(r.SchemaName, name, StringComparison.OrdinalIgnoreCase));

        public static Models Of(Setup setup)
        {
            var tables = setup.Tables.Select(t => SdkMetadataBridge.ToModel(t)).ToList();
            var index = setup.Tables.ToList().FindIndex(t => t.LogicalName == setup.Table);
            index.Should().BeGreaterThanOrEqualTo(0, $"the case names the table '{setup.Table}'");
            var table = tables[index];
            ColumnDefinition? standalone = setup.Standalone is null ? null : SdkMetadataBridge.ToModel(setup.Standalone);
            var position = setup.Tables[index].Attributes is { } attributes ? Array.FindIndex(attributes, a => a.LogicalName == setup.Column) : -1;
            var column = standalone ?? (position >= 0 ? table.Attributes![position] : throw new InvalidOperationException(
                $"The case names the column '{setup.Table}.{setup.Column}', which is not a column of its table."));
            return new Models
            {
                Tables = tables,
                Table = table,
                Column = column,
                Standalone = standalone,
                Relationships = (setup.Relationships ?? []).Select(r => (OneToManyRelationship)SdkMetadataBridge.ToModel(r)).ToList(),
                Formula = setup.Formula,
            };
        }

        /// <summary>The <see cref="MetadataJson"/> text of every model object of the case.</summary>
        public List<string> Json()
        {
            var json = Tables.Select(t => MetadataJson.Serialize(t)).ToList();
            if (Standalone is not null) json.Add(MetadataJson.SerializeColumn(Standalone));
            json.AddRange(Relationships.Select(r => MetadataJson.SerializeRelationship(r)));
            return json;
        }
    }

    // ---- dispatch by reflection (S.2h1a, Decision 6) ---------------------------------------------------------------------

    private static object? Dispatch(Call call, Models models) => call switch
    {
        Call.Translate => Invoke(new CalculatedColumns(SqlServerDialect.Instance), typeof(CalculatedColumns), "Translate", models),
        Call.Check => Invoke(new CalculatedColumns(SqlServerDialect.Instance), typeof(CalculatedColumns), "Check", models),
        Call.Rollup => Invoke(new RollupColumnsService(), typeof(RollupColumnsService), "Translate", models),
        Call.CalculatedStatic => Invoke(null, typeof(CalculatedTranslator), "Translate", models),
        _ => Invoke(null, typeof(FormulaTranslator), "Translate", models),
    };

    /// <summary>
    /// Calls the public member <paramref name="name"/> of <paramref name="type"/> whose first parameter takes a
    /// <see cref="TableDefinition"/>, else the one whose first parameter is an <see cref="EntityMetadata"/>, with the model objects of
    /// the case or their SDK form (each table converted once for the call, the column at its position, as the store's crossings did).
    /// </summary>
    private static object? Invoke(object? target, Type type, string name, Models models)
    {
        var flags = BindingFlags.Public | (target is null ? BindingFlags.Static : BindingFlags.Instance);
        var candidates = type.GetMethods(flags).Where(m => m.Name == name && m.GetParameters().Length > 2).ToList();
        var method = candidates.SingleOrDefault(m => m.GetParameters()[0].ParameterType.IsAssignableFrom(typeof(TableDefinition)))
            ?? candidates.Single(m => m.GetParameters()[0].ParameterType == typeof(EntityMetadata));
        var parameters = method.GetParameters();
        var model = parameters[0].ParameterType.IsAssignableFrom(typeof(TableDefinition));
        var sdk = model ? null : new SdkForms(models);
        var arguments = new object?[parameters.Length];
        var next = 0;
        arguments[next++] = model ? models.Table : sdk!.Table;
        arguments[next++] = model ? models.Column : sdk!.Column;
        if (type == typeof(FormulaTranslator)) arguments[next++] = models.Formula;
        // The text a column of the type of the definition is written with (S.2h1a, Decision 6): the parse is not under test.
        if (type == typeof(CalculatedTranslator))
            arguments[next++] = XamlWorkflowParser.ParseCalculated(models.Formula!, models.Table.LogicalName!, models.Column.LogicalName!, "System.String");
        arguments[next] = model ? (Func<string, TableDefinition?>)models.Find : (Func<string, EntityMetadata?>)sdk!.Find;
        next++;
        if (type == typeof(RollupColumnsService))
            arguments[next++] = model ? (Func<string, OneToManyRelationship?>)models.Relationship : (Func<string, OneToManyRelationshipMetadata?>)sdk!.Relationship;
        if (type == typeof(FormulaTranslator) || type == typeof(CalculatedTranslator))
        {
            arguments[next] = NoChain(parameters[next].ParameterType);
            next++;
            for (; next < parameters.Length; next++) arguments[next] = parameters[next].HasDefaultValue ? parameters[next].DefaultValue : null;
        }
        try
        {
            return method.Invoke(target, arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }

    /// <summary>A chain callback of the type <paramref name="delegateType"/> that throws "no chain" (as <c>Translator_can_be_called_directly</c>).</summary>
    private static Delegate NoChain(Type delegateType)
    {
        var invoke = delegateType.GetMethod("Invoke")!;
        var parameters = invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
        var thrown = Expression.Throw(Expression.New(typeof(InvalidOperationException).GetConstructor([typeof(string)])!, Expression.Constant("no chain")),
            invoke.ReturnType);
        return Expression.Lambda(delegateType, thrown, parameters).Compile();
    }

    /// <summary>The SDK form of the model objects of one call: each table converted once, the column at its position.</summary>
    private sealed class SdkForms
    {
        private readonly Models _models;
        private readonly Dictionary<TableDefinition, EntityMetadata> _tables = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<OneToManyRelationship, OneToManyRelationshipMetadata> _relationships = new(ReferenceEqualityComparer.Instance);

        public SdkForms(Models models)
        {
            _models = models;
            Table = SdkMetadataBridge.ToSdk(models.Table);
            _tables[models.Table] = Table;
            var index = models.Table.Attributes?.IndexOf(models.Column) ?? -1;
            Column = index >= 0 && Table.Attributes is { } columns && index < columns.Length ? columns[index] : SdkMetadataBridge.ToSdk(models.Column);
        }

        public EntityMetadata Table { get; }

        public AttributeMetadata Column { get; }

        public EntityMetadata? Find(string name) => _models.Find(name) is { } table
            ? _tables.TryGetValue(table, out var sdk) ? sdk : _tables[table] = SdkMetadataBridge.ToSdk(table)
            : null;

        public OneToManyRelationshipMetadata? Relationship(string name) => _models.Relationship(name) is { } relationship
            ? _relationships.TryGetValue(relationship, out var sdk)
                ? sdk
                : _relationships[relationship] = (OneToManyRelationshipMetadata)SdkMetadataBridge.ToSdk(relationship)
            : null;
    }

    // ---- the text of an outcome ------------------------------------------------------------------------------------------

    /// <summary>The definition, or <c>!{type}|{0x code}|{status}|{message}</c> of the refusal.</summary>
    private static string Outcome(Func<object?> run)
    {
        try
        {
            return TwinText.Of(run());
        }
        catch (Exception ex)
        {
            var (code, status) = ex is XrmdFaultException fault
                ? ($"0x{fault.ErrorCode:X8}", fault.HttpStatus.ToString(CultureInfo.InvariantCulture))
                : ("-", "-");
            return $"!{ex.GetType().Name}|{code}|{status}|{OneLine(ex.Message)}";
        }
    }

    private static string OneLine(string text) => text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");

    /// <summary>
    /// A value as text: a record as <c>{TypeName}(</c> its public instance properties in declaration order as <c>{Name}={value}</c>
    /// joined by <c>, </c> then <c>)</c>; a list as <c>[a, b]</c>; a string in double quotes; null as <c>null</c>; a number, a date
    /// (<c>O</c>) or a yes/no value invariant; an enum member by name. A value held where its type is not declared (a property or a
    /// list item of type <see cref="object"/>, a literal for instance) is followed by <c>:</c> and its CLR type name, so
    /// <c>Value=2:Int32</c> and <c>Value=2:Decimal</c> differ. A definition whose text would pass <see cref="Budget"/>
    /// characters (a tree that reads one value several times, written out each time) is written in its shared form: <c>shared #r where
    /// #1=…; #2=…</c>, each distinct record once, numbered children first, a record inside another written as its number.
    /// </summary>
    private static class TwinText
    {
        /// <summary>The longest text written out in full.</summary>
        private const int Budget = 16_384;

        private sealed class TooLong : Exception;

        public static string Of(object? value)
        {
            var text = new StringBuilder();
            try
            {
                Write(text, value, Write);
                return text.ToString();
            }
            catch (TooLong)
            {
                return Shared(value);
            }
        }

        /// <summary>Writes <paramref name="value"/>, its records through <paramref name="record"/>.</summary>
        private static void Write(StringBuilder text, object? value, Action<StringBuilder, object> record, bool untyped)
        {
            Write(text, value, record);
            if (untyped && value is not null && Scalar(value)) text.Append(':').Append(value.GetType().Name);
        }

        /// <summary>A value held where its type is not declared (an <see cref="object"/> slot): its CLR type is part of the pin.</summary>
        private static bool Untyped(Type? declared) => declared is null || declared == typeof(object);

        private static bool Scalar(object value) => value is string or bool or DateTime or DateTimeOffset or Enum or IFormattable;

        private static Type? ElementType(Type type) =>
            type.IsArray
                ? type.GetElementType()
                : type.GetInterfaces().Append(type)
                    .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    ?.GetGenericArguments()[0];

        private static void Write(StringBuilder text, object? value, Action<StringBuilder, object> record)
        {
            switch (value)
            {
                case null:
                    text.Append("null");
                    return;
                case string s:
                    text.Append('"').Append(OneLine(s).Replace("\"", "\\\"")).Append('"');
                    return;
                case bool b:
                    text.Append(b.ToString(CultureInfo.InvariantCulture));
                    return;
                case DateTime d:
                    text.Append(d.ToString("O", CultureInfo.InvariantCulture));
                    return;
                case DateTimeOffset d:
                    text.Append(d.ToString("O", CultureInfo.InvariantCulture));
                    return;
                case Enum e:
                    text.Append(e.ToString());
                    return;
                case IFormattable f:
                    text.Append(f.ToString(null, CultureInfo.InvariantCulture));
                    return;
                case IEnumerable list:
                    text.Append('[');
                    var first = true;
                    var untyped = Untyped(ElementType(list.GetType()));
                    foreach (var item in list)
                    {
                        if (!first) text.Append(", ");
                        first = false;
                        Write(text, item, record, untyped);
                    }
                    text.Append(']');
                    return;
                default:
                    record(text, value);
                    return;
            }
        }

        /// <summary>A record written out in full.</summary>
        private static void Write(StringBuilder text, object value)
        {
            if (text.Length > Budget) throw new TooLong();
            Record(text, value, (t, v, u) => Write(t, v, Write, u));
        }

        private static void Record(StringBuilder text, object value, Action<StringBuilder, object?, bool> property)
        {
            var type = value.GetType();
            text.Append(type.Name).Append('(');
            var separator = "";
            foreach (var p in Properties(type))
            {
                text.Append(separator).Append(p.Name).Append('=');
                property(text, p.GetValue(value), Untyped(p.PropertyType));
                separator = ", ";
            }
            text.Append(')');
        }

        /// <summary>The shared form: each distinct record (by its text, its records written as their numbers) once.</summary>
        private static string Shared(object? value)
        {
            var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
            var records = new List<string>();
            var known = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);

            void Number(StringBuilder text, object record)
            {
                if (!known.TryGetValue(record, out var reference))
                {
                    var own = new StringBuilder();
                    Record(own, record, (t, v, u) => Write(t, v, Number, u));
                    var key = own.ToString();
                    if (!numbers.TryGetValue(key, out var number))
                    {
                        records.Add(key);
                        numbers[key] = number = records.Count;
                    }
                    known[record] = reference = $"#{number}";
                }
                text.Append(reference);
            }

            var root = new StringBuilder();
            Write(root, value, Number);
            return $"shared {root} where {string.Join("; ", records.Select((r, i) => $"#{i + 1}={r}"))}";
        }

        /// <summary>The public instance properties of <paramref name="type"/>, those of its bases first, each type's in declaration order.</summary>
        private static IEnumerable<PropertyInfo> Properties(Type type)
        {
            var chain = new List<Type>();
            for (var t = type; t is not null && t != typeof(object); t = t.BaseType) chain.Insert(0, t);
            return chain.SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(p => p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.MetadataToken));
        }
    }

    // ---- the twin file ---------------------------------------------------------------------------------------------------

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>
    /// Compares <paramref name="text"/> with <c>tests/fixtures/computed-translation-twin/translations.txt</c>: a missing file is written
    /// once and the test fails; an existing file is never rewritten (as the other twin and golden directories).
    /// </summary>
    private static void AssertTwin(string text)
    {
        var path = Path.Combine(RepoRoot(), "tests", "fixtures", TwinDirectory, TwinName);
        var actual = Encoding.UTF8.GetBytes(text);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(actual);
            Assert.Fail($"twin file {TwinName} written, review and commit");
        }

        Encoding.UTF8.GetString(File.ReadAllBytes(path)).Should().Be(text);
        File.ReadAllBytes(path).Should().Equal(actual);
    }

    // ---- the corpus ------------------------------------------------------------------------------------------------------

    private static IEnumerable<Case> Corpus() =>
        [.. Calculated(), .. CalculatedRefused(), .. Formula(), .. FormulaStatic(), .. FormulaRefused(), .. Rollup(), .. RollupRefused(), .. Types()];

    private const string CalcOrder = CalcTests.Order;

    /// <summary>A case on a model of <see cref="CalculatedTranslatorTests"/> (or of any table set).</summary>
    private static Case On(string name, Call call, Func<IEnumerable<EntityMetadata>> tables, string table, string column) =>
        new(name, call, () => new Setup([.. tables()], table, column));

    private static Case Calc(string name, Func<CalcTests.Model> model, string column, string table = CalcOrder, Call call = Call.Translate) =>
        On(name, call, () => model().Tables.Values, table, column);

    /// <summary>A calculated column of <c>xrmv_calcorder</c> with <paramref name="others"/>, as <c>TranslateOrder</c>.</summary>
    private static Case Order(string name, Func<AttributeMetadata> column, params Func<AttributeMetadata>[] others)
        => new(name, Call.Translate, () =>
        {
            var c = column();
            return new Setup([.. new CalcTests.Model([c, .. others.Select(o => o())]).Tables.Values], CalcOrder, c.LogicalName);
        });

    private static string Xaml(string name) => CalcTests.Xaml(name);

    private static OptionSetMetadata Options(params int[] values) => CalcTests.Options(values);

    private static IEnumerable<Case> Calculated()
    {
        const string g = "calculated";
        yield return Order($"{g} fixture arithmetic-money", () => CalcTests.Calculated(new MoneyAttributeMetadata { LogicalName = "xrmv_total" }, Xaml("arithmetic-money")));
        yield return Order($"{g} fixture boolean-and-or", () => CalcTests.Calculated(new BooleanAttributeMetadata { LogicalName = "xrmv_isbig" }, Xaml("boolean-and-or")));
        yield return Order($"{g} fixture chained", () => CalcTests.Calculated(new DecimalAttributeMetadata { LogicalName = "xrmv_double", Precision = 2 }, Xaml("chained")),
            () => CalcTests.Calculated(new MoneyAttributeMetadata { LogicalName = "xrmv_total" }, Xaml("arithmetic-money")));
        yield return Order($"{g} fixture concat-related", () => CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_label", MaxLength = 200 }, Xaml("concat-related")));
        yield return Order($"{g} fixture conditional-dates", () => CalcTests.Calculated(new DateTimeAttributeMetadata { LogicalName = "xrmv_followup" }, Xaml("conditional-dates")));
        yield return Order($"{g} fixture diff-now", () => CalcTests.Calculated(new IntegerAttributeMetadata { LogicalName = "xrmv_age" }, Xaml("diff-now")));
        yield return Order($"{g} fixture picklist-branches", () => CalcTests.Calculated(CalcTests.Tier(), Xaml("picklist-branches")));
        yield return Order($"{g} fixture trim", () => CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_code", MaxLength = 100 }, Xaml("trim")));

        foreach (var (column, _) in RealCalculatedXamlTests.CalculatedColumns)
            yield return On($"{g} real {column}", Call.Translate, () => RealCalculatedXamlTests.Model().Values, CalcOrder, column);
        yield return On($"{g} real xrmv_fxtotal check", Call.Check, () => RealCalculatedXamlTests.Model().Values, CalcOrder, "xrmv_fxtotal");
        yield return On($"{g} real xrmv_total with a byte order mark", Call.Translate, () =>
        {
            var tables = RealCalculatedXamlTests.Model();
            ComputedColumnRulesSdk.SetFormula(tables[CalcOrder].Attributes.Single(a => a.LogicalName == "xrmv_total"), "\uFEFF" + RealCalculatedXamlTests.Real("xrmv_total"));
            return tables.Values;
        }, CalcOrder, "xrmv_total");

        // The accepted variants of CalculatedTranslatorTests.
        var empty = Xaml("picklist-branches").Replace("[New Object() { ConditionBranchStep2_2 }]", "[New Object() { Nothing }]");
        yield return Order($"{g} choice equal to an empty constant", () => CalcTests.Calculated(CalcTests.Tier(), empty));
        yield return Order($"{g} choice not equal to an empty constant", () => CalcTests.Calculated(CalcTests.Tier(),
            empty.Replace("x:Key=\"ConditionOperator\">Equal<", "x:Key=\"ConditionOperator\">NotEqual<")));
        yield return Calc($"{g} chain of 5", () => CalcTests.ChainOf(5), "xrmv_c1");
        yield return Calc($"{g} parent column reading its own parent", () => new CalcTests.Model([], [PCalc()]), "xrmv_pcalc", "account");
        yield return Order($"{g} reads a formula column", () => CalcTests.Calculated(new DecimalAttributeMetadata { LogicalName = "xrmv_double", Precision = 2 },
            CalcTests.Chain("xrmv_double", "xrmv_fx")), () => CalcTests.Formula(new DecimalAttributeMetadata { LogicalName = "xrmv_fx", Precision = 2 }, "Decimal(xrmv_amount) * 2"));
        yield return Calc($"{g} mixed chain of 3 and 3", () => CalcTests.MixedChainOf(3, 3), "xrmv_c1");
        yield return Calc($"{g} mixed chain of 5 and 5", () => CalcTests.MixedChainOf(5, 5), "xrmv_c1");
        yield return Calc($"{g} reads a parent formula column reading its own record", () => new CalcTests.Model([LabelReading("xrmv_pfx")],
            [CalcTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_pfx", MaxLength = 200 }, "name & \"!\"")]), "xrmv_label");
        yield return Order($"{g} one empty branch", () => CalcTests.Calculated(CalcTests.Tier(),
            Xaml("picklist-branches").Replace("Value=\"[SetAttributeValueStep1_1]\"", "Value=\"[Nothing]\"")));
        yield return Order($"{g} ADDHOURS on a user local date", () => CalcTests.Calculated(new DateTimeAttributeMetadata { LogicalName = "xrmv_followup" },
            Xaml("conditional-dates").Replace(">AddDays<", ">AddHours<")));
        yield return Order($"{g} DIFFINDAYS on dates of the same behavior", () => CalcTests.Calculated(new IntegerAttributeMetadata { LogicalName = "xrmv_age" },
            DiffOnShipDate().Replace("xrmv_shipdate", "xrmv_orderdate")));
        yield return Order($"{g} money base column", () => CalcTests.Calculated(new MoneyAttributeMetadata { LogicalName = "xrmv_total" },
            Xaml("arithmetic-money").Replace("Attribute=\"xrmv_amount\"", "Attribute=\"xrmv_amount_base\"")), AmountBase);
    }

    private static AttributeMetadata PCalc() =>
        CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_pcalc", MaxLength = 200 }, CalcTests.AccountReadingItsParent());

    /// <summary>concat-related.xaml with the parent column <paramref name="parentColumn"/> in place of <c>name</c>.</summary>
    private static AttributeMetadata LabelReading(string parentColumn) =>
        CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_label", MaxLength = 200 },
            Xaml("concat-related").Replace("Attribute=\"name\"", $"Attribute=\"{parentColumn}\""));

    private static AttributeMetadata AmountBase()
    {
        var amountBase = new MoneyAttributeMetadata { LogicalName = "xrmv_amount_base" };
        CalcTests.Set(amountBase, nameof(MoneyAttributeMetadata.IsBaseCurrency), true);
        CalcTests.Set(amountBase, nameof(AttributeMetadata.AttributeOf), "xrmv_amount");
        return amountBase;
    }

    /// <summary>diff-now.xaml with the current time replaced by a read of <c>xrmv_shipdate</c> (as <c>Diff_with_mixed_behaviors_is_refused</c>).</summary>
    private static string DiffOnShipDate() => System.Text.RegularExpressions.Regex.Replace(Xaml("diff-now"),
        "<mxswa:ActivityReference [^>]*>\\s*<mxswa:ActivityReference.Arguments>\\s*<InArgument [^>]*>Now</InArgument>.*?</mxswa:ActivityReference>",
        "<mxswa:GetEntityProperty Attribute=\"xrmv_shipdate\" Entity=\"[InputEntities(&quot;primaryEntity&quot;)]\" EntityName=\"xrmv_calcorder\" Value=\"[SetAttributeValueStep1_3]\" />",
        System.Text.RegularExpressions.RegexOptions.Singleline);

    /// <summary><c>xrmv_calcorder</c>'s columns with <c>xrmv_accountid</c> replaced by <paramref name="lookup"/>.</summary>
    private static List<AttributeMetadata> OrderColumnsWith(AttributeMetadata lookup)
    {
        var columns = CalcTests.OrderColumns();
        columns[columns.FindIndex(c => c.LogicalName == "xrmv_accountid")] = lookup;
        return columns;
    }

    private static LookupAttributeMetadata TypedLookup(string name, AttributeTypeCode? type, params string[] targets)
    {
        var lookup = new LookupAttributeMetadata { LogicalName = name, Targets = targets };
        if (type is not null) CalcTests.Set(lookup, nameof(AttributeMetadata.AttributeType), type);
        return lookup;
    }

    private static IEnumerable<Case> CalculatedRefused()
    {
        const string g = "calculated-refused";
        yield return Order($"{g} option value the column does not have", () => CalcTests.Calculated(
            new PicklistAttributeMetadata { LogicalName = "xrmv_tier", OptionSet = Options(100000000, 100000001) }, Xaml("picklist-branches")));
        yield return Calc($"{g} option value the compared column does not have", () =>
        {
            var columns = CalcTests.OrderColumns();
            columns[columns.FindIndex(c => c.LogicalName == "xrmv_status")] = new PicklistAttributeMetadata { LogicalName = "xrmv_status", OptionSet = Options(100000000) };
            return new CalcTests.Model([CalcTests.Calculated(CalcTests.Tier(), Xaml("picklist-branches"))], orderColumns: columns);
        }, "xrmv_tier");
        yield return Order($"{g} GreaterThan with an empty value", () => CalcTests.Calculated(CalcTests.Tier(), Xaml("picklist-branches")
            .Replace("Attribute=\"xrmv_status\" Entity", "Attribute=\"xrmv_quantity\" Entity")
            .Replace("[New Object() { ConditionBranchStep2_2 }]", "[New Object() { Nothing }]")
            .Replace("x:Key=\"ConditionOperator\">Equal<", "x:Key=\"ConditionOperator\">GreaterThan<")));
        yield return Calc($"{g} chain of 6", () => CalcTests.ChainOf(6), "xrmv_c1");
        yield return Calc($"{g} cycle", () => new CalcTests.Model([
            CalcTests.Calculated(new DecimalAttributeMetadata { LogicalName = "xrmv_a", Precision = 2 }, CalcTests.Chain("xrmv_a", "xrmv_b")),
            CalcTests.Calculated(new DecimalAttributeMetadata { LogicalName = "xrmv_b", Precision = 2 }, CalcTests.Chain("xrmv_b", "xrmv_a"))]), "xrmv_a");
        yield return Order($"{g} reads itself", () => CalcTests.Calculated(new DecimalAttributeMetadata { LogicalName = "xrmv_a", Precision = 2 }, CalcTests.Chain("xrmv_a", "xrmv_a")));
        yield return Calc($"{g} parent column reading its parent makes three tables", () => new CalcTests.Model([LabelReading("xrmv_pcalc")], [PCalc()]), "xrmv_label");
        yield return Calc($"{g} mixed chain of 5 and 6", () => CalcTests.MixedChainOf(5, 6), "xrmv_c1");
        yield return Calc($"{g} parent formula column reading its parent", () => new CalcTests.Model([LabelReading("xrmv_pfx")],
            [CalcTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_pfx", MaxLength = 200 }, "parentaccountid.name & \"!\"")]), "xrmv_label");
        yield return Calc($"{g} parent formula column reading its parent through another", () => new CalcTests.Model([LabelReading("xrmv_pfx2")],
        [
            CalcTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_pfx", MaxLength = 200 }, "parentaccountid.name & \"!\""),
            CalcTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_pfx2", MaxLength = 200 }, "xrmv_pfx & \"?\""),
        ]), "xrmv_label");
        yield return Calc($"{g} parent through a customer lookup", () => new CalcTests.Model(
            [CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_label", MaxLength = 200 }, Xaml("concat-related"))],
            orderColumns: OrderColumnsWith(TypedLookup("xrmv_accountid", AttributeTypeCode.Customer, "account", "contact"))), "xrmv_label");
        yield return Calc($"{g} parent through a lookup to several tables", () => new CalcTests.Model(
            [CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_label", MaxLength = 200 }, Xaml("concat-related"))],
            orderColumns: OrderColumnsWith(TypedLookup("xrmv_accountid", null, "account", "contact"))), "xrmv_label");
        yield return Order($"{g} DIFFINDAYS on dates of different behaviors", () => CalcTests.Calculated(new IntegerAttributeMetadata { LogicalName = "xrmv_age" }, DiffOnShipDate()));
        yield return Order($"{g} empty divisor", () => CalcTests.Calculated(new DecimalAttributeMetadata { LogicalName = "xrmv_double", Precision = 2 },
                Xaml("chained").Replace("{ SetAttributeValueStep1_2, SetAttributeValueStep1_3 }", "{ SetAttributeValueStep1_2, Nothing }")),
            () => CalcTests.Calculated(new MoneyAttributeMetadata { LogicalName = "xrmv_total" }, Xaml("arithmetic-money")));
        yield return Order($"{g} empty trim text", () => CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_code", MaxLength = 100 },
            Xaml("trim").Replace("{ SetAttributeValueStep1_2, SetAttributeValueStep1_3 }", "{ Nothing, SetAttributeValueStep1_3 }")));
        yield return Order($"{g} every branch empty", () => CalcTests.Calculated(CalcTests.Tier(), Xaml("picklist-branches")
            .Replace("Value=\"[SetAttributeValueStep1_1]\"", "Value=\"[Nothing]\"").Replace("Value=\"[SetAttributeValueStep2_1]\"", "Value=\"[Nothing]\"")));
        yield return Order($"{g} ADDHOURS on a date only value", () => CalcTests.Calculated(new DateTimeAttributeMetadata { LogicalName = "xrmv_followup" },
            Xaml("conditional-dates").Replace(">AddDays<", ">AddHours<").Replace("Attribute=\"xrmv_orderdate\"", "Attribute=\"xrmv_shipdate\"")));
        yield return Order($"{g} SUBTRACTHOURS on a date only calculated column", () => CalcTests.Calculated(new DateTimeAttributeMetadata { LogicalName = "xrmv_followup" },
                Xaml("conditional-dates").Replace(">AddDays<", ">SubtractHours<").Replace("Attribute=\"xrmv_orderdate\"", "Attribute=\"xrmv_shipcalc\"")),
            () => CalcTests.Calculated(new DateTimeAttributeMetadata { LogicalName = "xrmv_shipcalc", DateTimeBehavior = DateTimeBehavior.DateOnly },
                Xaml("conditional-dates").Replace("xrmv_followup", "xrmv_shipcalc")));
        yield return Order($"{g} target column mismatch", () => CalcTests.Calculated(new MoneyAttributeMetadata { LogicalName = "xrmv_other" }, Xaml("arithmetic-money")));
        yield return Order($"{g} unknown operator", () => CalcTests.Calculated(new MoneyAttributeMetadata { LogicalName = "xrmv_total" },
            Xaml("arithmetic-money").Replace("ExpressionOperator\">Multiply<", "ExpressionOperator\">POWER<")));
        yield return Order($"{g} workflow xaml", () => CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_label", MaxLength = 100 },
            CalcTests.RealWorkflow("OnCreate").Replace("\"xrmv_order\"", $"\"{CalcOrder}\"").Replace("&quot;xrmv_order&quot;", $"&quot;{CalcOrder}&quot;")));
        yield return Order($"{g} workflow xaml as exported", () => CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_label", MaxLength = 100 },
            CalcTests.RealWorkflow("OnCreate")));
        yield return Order($"{g} text result in a currency column", () => CalcTests.Calculated(new MoneyAttributeMetadata { LogicalName = "xrmv_label" }, Xaml("concat-related")));
        yield return Order($"{g} column without a value of its own", () => CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_label", MaxLength = 200 },
            Xaml("concat-related").Replace("Attribute=\"xrmv_name\"", "Attribute=\"xrmv_accountidname\"")), () =>
        {
            var lookupName = new StringAttributeMetadata { LogicalName = "xrmv_accountidname", MaxLength = 100 };
            CalcTests.Set(lookupName, nameof(AttributeMetadata.AttributeOf), "xrmv_accountid");
            return lookupName;
        });
        yield return Order($"{g} function argument of another type", () => CalcTests.Calculated(new DateTimeAttributeMetadata { LogicalName = "xrmv_followup" },
            Xaml("conditional-dates").Replace("Attribute=\"xrmv_orderdate\"", "Attribute=\"xrmv_name\"")));
        yield return Order($"{g} no definition", () => CalcTests.Calculated(new MoneyAttributeMetadata { LogicalName = "xrmv_total" }, ""));
        yield return Order($"{g} definition that does not parse", () => CalcTests.Calculated(new MoneyAttributeMetadata { LogicalName = "xrmv_total" }, "<Activity"));
        yield return Order($"{g} unknown column", () => CalcTests.Calculated(new MoneyAttributeMetadata { LogicalName = "xrmv_total" },
            Xaml("arithmetic-money").Replace("\"xrmv_amount\"", "\"xrmv_missing\"")));
        yield return Order($"{g} RetrieveCurrentTime", () => CalcTests.Calculated(new IntegerAttributeMetadata { LogicalName = "xrmv_age" },
            Xaml("diff-now").Replace(">Now<", ">RetrieveCurrentTime<")));
        yield return Order($"{g} ADDDAYS in capitals", () => CalcTests.Calculated(new DateTimeAttributeMetadata { LogicalName = "xrmv_followup" },
            Xaml("conditional-dates").Replace(">AddDays<", ">ADDDAYS<")));
        yield return On($"{g} real xrmv_age with another TargetType", Call.Translate, () =>
        {
            var tables = RealCalculatedXamlTests.Model();
            ComputedColumnRulesSdk.SetFormula(tables[CalcOrder].Attributes.Single(a => a.LogicalName == "xrmv_age"),
                RealCalculatedXamlTests.Real("xrmv_age").Replace("Value=\"x:Int32\"", "Value=\"x:String\""));
            return tables.Values;
        }, CalcOrder, "xrmv_age");
    }

    // ---- formula columns -------------------------------------------------------------------------------------------------

    private const string FxOrder = FxTests.Order;

    /// <summary>A formula column <c>xrmv_fx</c> of the type of <paramref name="column"/> with <paramref name="formula"/>, as <c>Fx</c>.</summary>
    private static Case Fx(string name, Func<AttributeMetadata> column, string formula, Call call = Call.Translate) =>
        new(name, call, () =>
        {
            var c = column();
            c.LogicalName = "xrmv_fx";
            return new Setup([.. new FxTests.Model(FxTests.Formula(c, formula)).Tables.Values], FxOrder, "xrmv_fx");
        });

    private static Case FxOn(string name, Func<FxTests.Model> model, string column, Call call = Call.Translate) =>
        On(name, call, () => model().Tables.Values, FxOrder, column);

    private static Func<AttributeMetadata> Text => FxTests.Text;

    private static Func<AttributeMetadata> Number => FxTests.Number;

    private static Func<AttributeMetadata> Yes => () => new BooleanAttributeMetadata();

    /// <summary>
    /// The model of <see cref="FormulaTranslatorTests"/> with <paramref name="extra"/> columns, its lookup's SchemaName
    /// <c>xrmv_AccountId</c> (its navigation property, as <c>WithNavigation</c>) and <paramref name="relationship"/> when given.
    /// </summary>
    private static FxTests.Model WithNavigation(OneToManyRelationshipMetadata? relationship, params AttributeMetadata[] extra)
    {
        var model = new FxTests.Model(extra);
        var order = model.Tables[FxOrder];
        order.Attributes.OfType<LookupAttributeMetadata>().Single().SchemaName = "xrmv_AccountId";
        if (relationship is not null) order.SetRelationships([relationship], []);
        return model;
    }

    private static JsonDocument Values() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tests", "fixtures", "formula", "values.json")));

    private static readonly HashSet<string> TextValues = new(StringComparer.Ordinal) { "xrmv_fxtext", "xrmv_fxacc", "xrmv_fxpad", "xrmv_fxlabel" };

    /// <summary>
    /// The formulas of <c>fixtures/formula/values.json</c> (<c>definitions_as_stored</c>, then <c>followup.definitions</c>) as formula
    /// columns of the model of <see cref="FormulaTranslatorTests"/>, with the <c>xrmv_amount</c> (Decimal) they read and the lookup's
    /// navigation property <c>xrmv_AccountId</c>.
    /// </summary>
    private static (FxTests.Model Model, List<string> Columns) ValuesModel(params AttributeMetadata[] more)
    {
        using var values = Values();
        var definitions = values.RootElement.GetProperty("definitions_as_stored").EnumerateObject()
            .Concat(values.RootElement.GetProperty("followup").GetProperty("definitions").EnumerateObject())
            .Select(p => (p.Name, Formula: p.Value.GetString()!)).ToList();
        var columns = definitions.Select(d => FxTests.Formula(TextValues.Contains(d.Name)
            ? new StringAttributeMetadata { LogicalName = d.Name, MaxLength = 200 }
            : (AttributeMetadata)new DecimalAttributeMetadata { LogicalName = d.Name, Precision = 2 }, d.Formula));
        var model = WithNavigation(null, [new DecimalAttributeMetadata { LogicalName = "xrmv_amount", Precision = 2 }, .. columns, .. more]);
        return (model, definitions.Select(d => d.Name).ToList());
    }

    private static IEnumerable<Case> Formula()
    {
        const string g = "formula";
        foreach (var column in ValuesModel().Columns)
        {
            yield return FxOn($"{g} values {column} translate", () => ValuesModel().Model, column);
            yield return FxOn($"{g} values {column} check", () => ValuesModel().Model, column, Call.Check);
        }
        foreach (var c in ValuesRefusedByDataverse(g, refused: false)) yield return c;

        FxTests.Model Parity() => new(
            FxTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_fxlabel", MaxLength = 100 }, "=Upper(xrmv_code) & \"-\" & Text(xrmv_qty, \"0\")"),
            FxTests.Formula(new BooleanAttributeMetadata { LogicalName = "xrmv_fxnodue" }, "=IsBlank(xrmv_duedate)"),
            FxTests.Formula(new DateTimeAttributeMetadata { LogicalName = "xrmv_fxplus3", DateTimeBehavior = DateTimeBehavior.UserLocal }, "=DateAdd(xrmv_startedon,3,TimeUnit.Days)"));
        foreach (var column in new[] { "xrmv_fxlabel", "xrmv_fxnodue", "xrmv_fxplus3" })
        {
            yield return FxOn($"{g} parity {column}", Parity, column);
            yield return FxOn($"{g} parity {column} check", Parity, column, Call.Check);
        }

        (string, Func<AttributeMetadata>, string)[] accepted =
        [
            ("text", Text, "Upper(xrmv_code)"),
            ("text", Text, "=Upper(xrmv_code)"),
            ("number", Number, "Mod(xrmv_qty, 0) + 1"),
            ("float", () => new DoubleAttributeMetadata(), "Sqrt(-1) + 1"),
            ("number", Number, "xrmv_qty / 0 + 1"),
            ("number", Number, "(xrmv_qty * 1000000) * 1000000 + 1"),
            ("number", Number, "Blank() + xrmv_qty"),
            ("text", Text, "Left(xrmv_code, -1) & \"x\""),
            ("number", Number, "Max(xrmv_qty / 0, 1)"),
            ("number", Number, "Abs(xrmv_qty) + Len(xrmv_code)"),
            ("yes/no", Yes, "IsBlank(xrmv_qty / 0)"),
            ("number", Number, "If(xrmv_qty / 0 > 1, 1, 0)"),
            ("yes/no", Yes, "And(xrmv_qty > 1, xrmv_qty / 0 > 1)"),
            ("number", Number, "If(xrmv_qty > 0, 10 / xrmv_qty) + 1"),
            ("number", Number, "Day(DateAdd(xrmv_duedate, 1, TimeUnit.Years)) + 1"),
            ("text", Text, "If(xrmv_qty > 10 && !IsBlank(xrmv_code), \"big\", xrmv_qty = Blank(), \"none\", \"small\")"),
            ("text", Text, "Switch(xrmv_qty, 1, \"one\", 2, \"two\")"),
            ("yes/no", Yes, "\"AB\" in xrmv_code"),
            ("float", () => new DoubleAttributeMetadata(), "xrmv_qty ^ 2"),
            ("number", Number, "Mod(xrmv_qty, 3)"),
            ("number", Number, "DateDiff(xrmv_duedate, UTCToday(), TimeUnit.Months)"),
            ("yes/no", Yes, "xrmv_qty <> 5"),
            ("yes/no", Yes, "xrmv_qty = 5"),
            ("yes/no", Yes, "Not(xrmv_code = \"A\")"),
            ("yes/no", Yes, "xrmv_flag <> false"),
            ("yes/no", Yes, "xrmv_code = xrmv_accountid.name"),
            ("yes/no", Yes, "xrmv_duedate > UTCToday()"),
            ("yes/no", Yes, "IsUTCToday(xrmv_startedon)"),
            ("yes/no", Yes, "IsUTCToday(xrmv_duedate)"),
            ("number", Number, "xrmv_qty + 1"),
            ("text", Text, "Substitute(xrmv_code, \"a\", \"b\", 2)"),
            ("text", Text, "Substitute(xrmv_code, \"a\", \"b\", 100)"),
            ("text", Text, "Text(xrmv_qty, \"#-000\")"),
            ("whole number", () => new IntegerAttributeMetadata(), "xrmv_qty + 1"),
            ("number", Number, "Decimal(xrmv_price) * 2"),
            ("text", Text, "Upper(xrmv_accountid.name)"),
            ("text", Text, "ThisRecord.xrmv_accountid.name"),
            ("number", Number, "Max(Blank(), -5)"),
            ("number", Number, "Min(xrmv_qty, -5)"),
            ("number", Number, "Max(xrmv_qty / 0, xrmv_qty)"),
            ("number", Number, "Max(xrmv_qty, Blank()) + 1"),
            ("number", Number, "Max(xrmv_qty, 2) + 1"),
            ("text", Text, "xrmv_code & \";\""),
            ("number", Number, "If(Blank() = 0, 1, 0)"),
            ("number", Number, "Mod(-7, 3)"),
            ("text", Text, "Lower('Order Code')"),
            ("text", Text, "ThisRecord.'Order Code'"),
            ("text", Text, "=\"" + new string('a', 998) + "\""),
            ("number", Number, "DateDiff(xrmv_startedon, Now(), TimeUnit.Hours)"),
        ];
        foreach (var (kind, column, formula) in accepted)
            yield return Fx($"{g} {kind} {Short(formula)}", column, formula);

        yield return FxOn($"{g} navigation property", () => WithNavigation(null,
            FxTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_fx", MaxLength = 200 }, "xrmv_AccountId.name")), "xrmv_fx");
        yield return FxOn($"{g} navigation property of the relationship", () => WithNavigation(Renamed(),
            FxTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_fx", MaxLength = 200 }, "xrmv_Customer.name")), "xrmv_fx");
        yield return FxOn($"{g} chain of 10", () => FxTests.ChainOf(10), "xrmv_f1");

        foreach (var c in SizeCases()) yield return c;
    }

    private static OneToManyRelationshipMetadata Renamed() => new()
    {
        SchemaName = "xrmv_account_order", ReferencingEntity = FxOrder, ReferencingAttribute = "xrmv_accountid", ReferencedEntity = "account",
        ReferencingEntityNavigationPropertyName = "xrmv_Customer",
    };

    /// <summary>A formula, cut with its length when longer than 80 characters; <c>(empty)</c> for none.</summary>
    private static string Short(string formula) =>
        formula.Length == 0 ? "(empty)" : formula.Length <= 80 ? formula : $"{formula[..60]}… ({formula.Length} characters)";

    /// <summary>The translations and checks of <see cref="FormulaSqlSizeTests"/>, on its table <c>xrmv_fxorder</c> (<see cref="TestMetadata"/>).</summary>
    private static IEnumerable<Case> SizeCases()
    {
        const string g = "formula";
        Case Size(string name, string column, Dictionary<string, string> formulas, Call call) =>
            new($"{g} sql-size {name} {(call == Call.Check ? "check" : "translate")}", call, () => new Setup(SizeTables(formulas), SizeTests.Order, column));
        IEnumerable<Case> Both(string name, string column, Dictionary<string, string> formulas) =>
            [Size(name, column, formulas, Call.Translate), Size(name, column, formulas, Call.Check)];
        IEnumerable<Case> One(string name, string column, string formula) => Both(name, column, new() { [column] = formula });

        foreach (var depth in new[] { 10, 20 })
            foreach (var c in One($"nested blank-safe equality {depth}", "xrmv_fxdec", SizeTests.NestedIfEqual(depth))) yield return c;
        var conditional = "If(xrmv_qty>1,xrmv_amount)";
        for (var i = 0; i < 4; i++) conditional = $"If({conditional}={conditional},xrmv_amount)";
        foreach (var c in One("equality of two nested conditionals", "xrmv_fxdec", conditional)) yield return c;
        foreach (var depth in new[] { 5, 10 })
        {
            var formula = "xrmv_qty";
            for (var i = 0; i < depth; i++) formula = $"Switch({formula},1,1,2,2,3,3,4,4)";
            foreach (var c in One($"nested switch {depth}", "xrmv_fxdec", formula)) yield return c;
        }
        var fourTimes = new Dictionary<string, string> { ["xrmv_fxchain1"] = "xrmv_amount*2" };
        for (var i = 2; i <= 10; i++)
            fourTimes[$"xrmv_fxchain{i}"] = $"If(xrmv_fxchain{i - 1}=xrmv_fxchain{i - 1}, xrmv_fxchain{i - 1}*xrmv_fxchain{i - 1})";
        foreach (var link in new[] { 5, 10 })
            foreach (var c in Both($"chain reading the previous link four times {link}", $"xrmv_fxchain{link}", fourTimes)) yield return c;
        foreach (var depth in new[] { 11, 15, 30 })
        {
            foreach (var c in One($"nested if {depth} decimal", "xrmv_fxdec", SizeTests.NestedIf(depth))) yield return c;
            foreach (var c in One($"nested if {depth} text", "xrmv_fxtext", SizeTests.NestedIf(depth, "\"a\"", "\"b\""))) yield return c;
            foreach (var c in One($"nested if {depth} yes/no", "xrmv_fxbool", SizeTests.NestedIf(depth, "true", "xrmv_qty=3"))) yield return c;
        }
        foreach (var depth in new[] { 11, 18 })
        {
            var formula = "If(xrmv_qty/2>0,1/xrmv_qty,Blank())";
            for (var i = 1; i < depth; i++) formula = $"If(xrmv_qty/{i + 2}>{i},{formula}+1,Max(xrmv_qty/{i},Blank()))";
            foreach (var c in One($"nested if on errors {depth} decimal", "xrmv_fxdec", formula)) yield return c;
            foreach (var c in One($"nested if on errors {depth} yes/no", "xrmv_fxbool", SizeTests.NestedIf(depth, "IsBlank(xrmv_qty/0)", "xrmv_qty/3>1"))) yield return c;
        }
        var yesNo = "xrmv_qty>0";
        for (var i = 0; i < 12; i++) yesNo = $"Not(If({yesNo},xrmv_qty>{i},false))";
        foreach (var c in One("nested yes/no values", "xrmv_fxbool", yesNo)) yield return c;
        foreach (var c in One("substitute with an instance", "xrmv_fxtext", "Substitute(xrmv_code,\"a\",\"b\",100)")) yield return c;
        foreach (var c in One("29 substitutes with an instance", "xrmv_fxtext", string.Join("&", Enumerable.Repeat("Substitute(xrmv_code,\"a\",\"b\",100)", 29)))) yield return c;
        var terms = string.Join("+", Enumerable.Repeat("xrmv_qty", 85));
        var applies = new Dictionary<string, string>
        {
            ["xrmv_fxchain1"] = "xrmv_qty+" + terms, ["xrmv_fxchain2"] = "xrmv_fxchain1+" + terms, ["xrmv_fxchain3"] = "xrmv_fxchain2+" + terms,
        };
        foreach (var link in new[] { 2, 3 })
            foreach (var c in Both($"chain of sums {link}", $"xrmv_fxchain{link}", applies)) yield return c;
    }

    /// <summary>
    /// The tables of <see cref="TestMetadata"/> as fresh SDK copies, every formula column of <c>xrmv_fxorder</c> without a definition
    /// but those of <paramref name="formulas"/> (the shared fixture is never changed: other tests define its formulas).
    /// </summary>
    private static List<EntityMetadata> SizeTables(Dictionary<string, string> formulas)
    {
        var tables = TestMetadata.Instance.GetAllTables().Select(t => SdkMetadataBridge.ToSdk(t)).ToList();
        foreach (var attribute in tables.Single(t => t.LogicalName == SizeTests.Order).Attributes.Where(a => a.SourceType == ComputedColumnRules.Formula))
            ComputedColumnRulesSdk.SetFormula(attribute, formulas.GetValueOrDefault(attribute.LogicalName));
        return tables;
    }

    private static IEnumerable<Case> FormulaStatic()
    {
        yield return new("formula-static translator called directly", Call.FormulaStatic, () => new Setup(
            [.. new FxTests.Model(FxTests.Formula(new DecimalAttributeMetadata { LogicalName = "xrmv_fx", Precision = 2 }, "unused")).Tables.Values],
            FxOrder, "xrmv_fx", Formula: "=xrmv_qty * 2 - 10%"));
        yield return new("formula-static chained column", Call.FormulaStatic, () => new Setup(
            [.. FxTests.ChainOf(2).Tables.Values], FxOrder, "xrmv_f1", Formula: "xrmv_f2 + 1"));
    }

    /// <summary>
    /// The <c>refused</c> keys of <c>values.json</c> (what Dataverse refused) as formula columns of the model of the values: those
    /// xrmverse refuses (<paramref name="refused"/>) or those it reads (a leading <c>=</c>, which xrmverse strips).
    /// </summary>
    private static IEnumerable<Case> ValuesRefusedByDataverse(string group, bool refused)
    {
        var formulas = new Dictionary<string, (Func<AttributeMetadata> Column, string Formula, bool Refused)>(StringComparer.Ordinal)
        {
            ["Weekday(xrmv_startedon)"] = (Number, "Weekday(xrmv_startedon)", true),
            ["xrmv_accountid.name"] = (Text, "xrmv_accountid.name", true),
            ["xrmv_accountid.'Account Name'"] = (Text, "xrmv_accountid.'Account Name'", true),
            ["leading '=' in FormulaDefinition via Web API"] = (Number, "=xrmv_amount * xrmv_qty", false),
            ["',' argument separator with an Italian user"] = (Number, "Round(xrmv_amount / 7; 2)", true),
        };
        List<string> keys;
        using (var values = Values())
            keys = values.RootElement.GetProperty("refused").EnumerateObject().Select(p => p.Name).ToList();
        formulas.Keys.Should().BeEquivalentTo(keys, "each refused key of values.json has its case");
        foreach (var key in keys.Where(k => formulas[k].Refused == refused))
        {
            var (column, formula, _) = formulas[key];
            yield return FxOn($"{group} values refused by Dataverse {key}", () =>
            {
                var c = column();
                c.LogicalName = "xrmv_fxcase";
                return ValuesModel(FxTests.Formula(c, formula)).Model;
            }, "xrmv_fxcase");
        }
    }

    private static IEnumerable<Case> FormulaRefused()
    {
        const string g = "formula-refused";
        foreach (var c in ValuesRefusedByDataverse(g, refused: true)) yield return c;

        (string, Func<AttributeMetadata>, string)[] refused =
        [
            ("number", Number, "Day(xrmv_startedon)"),
            ("text", Text, "Proper(xrmv_code)"),
            ("text", Text, "Foo(xrmv_code)"),
            ("number", Number, "IfError(xrmv_qty / 0, 1)"),
            ("yes/no", Yes, "IsError(xrmv_qty)"),
            ("number", Number, "Weekday(xrmv_duedate, StartOfWeek.Monday)"),
            ("text", Text, "Substitute(xrmv_code, \"a\", \"b\", xrmv_qty)"),
            ("text", Text, "Substitute(xrmv_code, \"a\", \"b\", 1 + 1)"),
            ("text", Text, "Substitute(xrmv_code, \"a\", \"b\", 101)"),
            ("text", Text, "Substitute(xrmv_code, \"a\", \"b\", 0)"),
            ("text", Text, "Substitute(xrmv_code, \"a\", \"b\", 1.5)"),
            ("text", Text, "Substitute(xrmv_code, \"a\", \"b\", -1)"),
            ("text", Text, "Upper(xrmv_qty)"),
            ("text", Text, "Upper(xrmv_startedon)"),
            ("text", Text, "12 & \"a\""),
            ("text", Text, "Text(xrmv_qty)"),
            ("text", Text, "Text(xrmv_qty, \"0.00\")"),
            ("text", Text, "Text(xrmv_qty, \"#,##0\")"),
            ("number", Number, "Upper(xrmv_code)"),
            ("text", Text, "xrmv_qty + 1"),
            ("currency", () => new MoneyAttributeMetadata(), "1"),
            ("choice", () => new PicklistAttributeMetadata(), "1"),
            ("number", Number, "xrmv_price * 2"),
            ("number", Number, "Decimal(xrmv_price_base)"),
            ("text", Text, "xrmv_accountid.parentaccountid.name"),
            ("number", Number, "If(xrmv_qty > 0; 1; 0)"),
            ("number", Number, "Round(xrmv_qty; 2)"),
            ("number", Number, "xrmv_qty * 1,5"),
            ("text", Text, "\"" + new string('a', 999) + "\""),
            ("number", Number, "DateDiff(xrmv_startedon, xrmv_duedate)"),
            ("number", Number, "xrmv_qty +"),
            ("number", Number, "xrmv_nope + 1"),
            ("number", Number, "Round(xrmv_qty)"),
            ("number", Number, ""),
            ("number", Number, "xrmv_fx + 1"),
        ];
        foreach (var (kind, column, formula) in refused)
            yield return Fx($"{g} {kind} {Short(formula)}", column, formula);

        yield return FxOn($"{g} logical name of the lookup", () => WithNavigation(null,
            FxTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_fx", MaxLength = 200 }, "xrmv_accountid.name")), "xrmv_fx");
        yield return FxOn($"{g} default navigation property beside the relationship's", () => WithNavigation(Renamed(),
            FxTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_fx", MaxLength = 200 }, "xrmv_AccountId.name")), "xrmv_fx");
        yield return FxOn($"{g} a column whose type changed", () =>
        {
            var model = new FxTests.Model(FxTests.Formula(new DecimalAttributeMetadata { LogicalName = "xrmv_fx", Precision = 2 }, "xrmv_qty + 1"));
            var table = model.Tables[FxOrder];
            table.SetAttributes([.. table.Attributes.Where(a => a.LogicalName != "xrmv_qty"), new DoubleAttributeMetadata { LogicalName = "xrmv_qty" }]);
            return model;
        }, "xrmv_fx");
        yield return FxOn($"{g} cycle", () => new FxTests.Model(
            FxTests.Formula(new DecimalAttributeMetadata { LogicalName = "xrmv_f1", Precision = 2 }, "xrmv_f2 + 1"),
            FxTests.Formula(new DecimalAttributeMetadata { LogicalName = "xrmv_f2", Precision = 2 }, "xrmv_f1")), "xrmv_f1");
        yield return FxOn($"{g} chain of 11", () => FxTests.ChainOf(11), "xrmv_f1");
    }

    // ---- rollup columns --------------------------------------------------------------------------------------------------

    /// <summary>
    /// A rollup column of <c>account</c> of a model of <see cref="RollupTranslatorTests"/>, as its <c>Model.Translate</c>: the column
    /// <paramref name="column"/> of the table, or <paramref name="make"/> (a column that is not one of the table's), defined by
    /// <paramref name="xaml"/> when given.
    /// </summary>
    private static Case Roll(string name, string column, string? xaml = null, Func<AttributeMetadata>? make = null, bool hierarchical = true,
        Action<RollTests.Model>? change = null) =>
        new(name, Call.Rollup, () =>
        {
            var model = new RollTests.Model(hierarchical);
            change?.Invoke(model);
            var standalone = make?.Invoke();
            var attribute = standalone ?? model.Tables["account"].Attributes.Single(a => a.LogicalName == column);
            if (xaml is not null) RollTests.Rollup(attribute, xaml);
            return new Setup([.. model.Tables.Values], "account", column, standalone, [.. model.Relationships.Values]);
        });

    private static Case RollNew(string name, string xaml, bool hierarchical = true, Action<RollTests.Model>? change = null) =>
        Roll(name, "xrmv_new", xaml, () => new IntegerAttributeMetadata { LogicalName = "xrmv_new" }, hierarchical, change);

    private static IEnumerable<Case> Rollup()
    {
        const string g = "rollup";
        foreach (var hierarchical in new[] { true, false })
        {
            var h = hierarchical ? "" : " not hierarchical";
            foreach (var column in new[] { "xrmv_ordertotal", "xrmv_ordercount", "xrmv_lastorder", "xrmv_treebudget" })
                yield return Roll($"{g} real {column}{h}", column, hierarchical: hierarchical);
            yield return Roll($"{g} real xrmv_avgamount{h}", "xrmv_avgamount", RollTests.Real("xrmv_avgamount"),
                () => new DecimalAttributeMetadata { LogicalName = "xrmv_avgamount" }, hierarchical);
            yield return Roll($"{g} real xrmv_firstorder{h}", "xrmv_firstorder", RollTests.Real("xrmv_firstorder"),
                () => new DateTimeAttributeMetadata { LogicalName = "xrmv_firstorder", DateTimeBehavior = DateTimeBehavior.UserLocal }, hierarchical);
            yield return Roll($"{g} real xrmv_wonprice{h}", "xrmv_wonprice", RollTests.Real("xrmv_wonprice"),
                () => new MoneyAttributeMetadata { LogicalName = "xrmv_wonprice" }, hierarchical);
            yield return Roll($"{g} real xrmv_treeorders{h}", "xrmv_treeorders", RollTests.Real("xrmv_treeorders"),
                () => new IntegerAttributeMetadata { LogicalName = "xrmv_treeorders" }, hierarchical);
            yield return Roll($"{g} designer xrmv_firstorder{h}", "xrmv_firstorder", RollTests.Designer("xrmv_firstorder"),
                () => new DateTimeAttributeMetadata { LogicalName = "xrmv_firstorder", DateTimeBehavior = DateTimeBehavior.UserLocal }, hierarchical);
            yield return Roll($"{g} designer xrmv_treeorders{h}", "xrmv_treeorders", RollTests.Designer("xrmv_treeorders"),
                () => new IntegerAttributeMetadata { LogicalName = "xrmv_treeorders" }, hierarchical);
            yield return RollNew($"{g} fixture source-filter{h}", RollTests.Fixture("source-filter"), hierarchical);
            yield return Roll($"{g} fixture two-conditions{h}", "xrmv_bigtotal", RollTests.Fixture("two-conditions"),
                () => new DecimalAttributeMetadata { LogicalName = "xrmv_bigtotal" }, hierarchical);
            yield return Roll($"{g} fixture minimum{h}", "xrmv_firstorder", RollTests.Fixture("minimum"),
                () => new DateTimeAttributeMetadata { LogicalName = "xrmv_firstorder", DateTimeBehavior = DateTimeBehavior.UserLocal }, hierarchical);
            yield return Roll($"{g} fixture average{h}", "xrmv_avgamount", RollTests.Fixture("average"),
                () => new DecimalAttributeMetadata { LogicalName = "xrmv_avgamount" }, hierarchical);
            yield return Roll($"{g} fixture currency-sum{h}", "xrmv_wonprice", RollTests.Fixture("currency-sum"),
                () => new MoneyAttributeMetadata { LogicalName = "xrmv_wonprice" }, hierarchical);
        }
        yield return Roll($"{g} xrmv_ordertotal as a maximum", "xrmv_ordertotal", RollTests.Real("xrmv_ordertotal").Replace(">Sum<", ">Maximum<"));
        yield return RollNew($"{g} relationship named in another case", RollTests.Real("xrmv_ordercount")
            .Replace(RollTests.OrderRelationship, RollTests.OrderRelationship.ToUpperInvariant()));
    }

    private static IEnumerable<Case> RollupRefused()
    {
        const string g = "rollup-refused";
        var count = RollTests.Real("xrmv_ordercount");
        yield return RollNew($"{g} relationship display name and key disagree", count.Replace($"DisplayName=\"{RollTests.OrderLink}\"",
            "DisplayName=\"xrmv_calcorder.xrmv_otherid.xrmv_calcorder_AccountId_account\""));
        yield return RollNew($"{g} aggregated table of another name", count.Replace("EntityName=\"xrmv_calcorder\" />", "EntityName=\"account\" />"));
        yield return RollNew($"{g} unknown aggregate operator", RollTests.Real("xrmv_ordertotal").Replace("x:Key=\"ExpressionOperator\">Sum<", "x:Key=\"ExpressionOperator\">Median<"));
        yield return RollNew($"{g} unknown relationship", count.Replace(RollTests.OrderRelationship, "xrmv_calcorder_nosuch_account"));
        yield return RollNew($"{g} relationship through another lookup", count.Replace(".xrmv_accountid.", ".xrmv_name.").Replace("#xrmv_accountid#", "#xrmv_name#"));
        yield return RollNew($"{g} lookup that is not one", count, change: m => ReplaceOrderColumn(m, new StringAttributeMetadata { LogicalName = "xrmv_accountid", MaxLength = 100 }));
        yield return RollNew($"{g} self-referential related rows", count
            .Replace(RollTests.OrderLink, "account.parentaccountid.account_parent_account")
            .Replace(RollTests.OrderKey, "relatedlinked_account_parent_account#parentaccountid#account#Temp")
            .Replace("EntityName=\"xrmv_calcorder\"", "EntityName=\"account\"")
            .Replace("Attribute=\"xrmv_calcorderid\"", "Attribute=\"accountid\""));
        foreach (var table in new[] { "activitypointer", "activityparty" })
            yield return RollNew($"{g} related rows of {table}", count
                .Replace(RollTests.OrderLink, $"{table}.regardingobjectid.account_{table}")
                .Replace(RollTests.OrderKey, $"relatedlinked_account_{table}#regardingobjectid#{table}#Temp")
                .Replace("EntityName=\"xrmv_calcorder\"", $"EntityName=\"{table}\"")
                .Replace("Attribute=\"xrmv_calcorderid\"", $"Attribute=\"{table}id\""));
        var budget = RollTests.Real("xrmv_treebudget");
        yield return Roll($"{g} hierarchy that is not hierarchical", "xrmv_treebudget", hierarchical: false);
        yield return Roll($"{g} hierarchy of another relationship", "xrmv_treebudget",
            budget.Replace("Default=\"account_parent_account\"", $"Default=\"{RollTests.OrderRelationship}\""));
        yield return Roll($"{g} hierarchy of no relationship", "xrmv_treebudget", budget.Replace("Default=\"account_parent_account\"", "Default=\"account_nosuch_account\""));
        yield return Roll($"{g} neither related rows nor hierarchy", "xrmv_treebudget", budget.Replace("Default=\"account_parent_account\"", "Default=\"[Nothing]\""));
        yield return RollNew($"{g} calculated column definition", File.ReadAllText(Path.Combine(RealCalculatedXamlTests.RealDirectory, "xrmv_calcorder-xrmv_net.xaml")));
        yield return RollNew($"{g} unsupported operator on the related rows", RollTests.Real("xrmv_ordertotal")
            .Replace("x:Key=\"ConditionOperator\">Equal<", "x:Key=\"ConditionOperator\">Like<"));
        yield return RollNew($"{g} unsupported operator on its own rows", RollTests.Fixture("source-filter")
            .Replace("x:Key=\"ConditionOperator\">NotNull<", "x:Key=\"ConditionOperator\">Under<"));
        yield return RollNew($"{g} filter on a column that does not exist", RollTests.Real("xrmv_ordertotal").Replace("Attribute=\"xrmv_status\"", "Attribute=\"xrmv_nosuch\""));
        yield return RollNew($"{g} option value not in the set", RollTests.Real("xrmv_ordertotal").Replace("OptionSetValue, \"2\"", "OptionSetValue, \"5\""));
        yield return RollNew($"{g} literal of another type", RollTests.Real("xrmv_ordertotal").Replace("Attribute=\"xrmv_status\"", "Attribute=\"xrmv_name\""));
        yield return RollNew($"{g} variable of another section", RollTests.Fixture("source-filter").Replace("""
                    EntityName="xrmv_calcorder" />
            """.Trim(), """
                    EntityName="xrmv_calcorder" />
                    <Sequence.Variables>
                      <Variable x:TypeArguments="x:Boolean" Default="False" Name="RollupRuleStep1_9" />
                    </Sequence.Variables>
                    <mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.EvaluateCondition, Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" DisplayName="EvaluateCondition">
                      <mxswa:ActivityReference.Arguments>
                        <InArgument x:TypeArguments="mxsq:ConditionOperator" x:Key="ConditionOperator">NotNull</InArgument>
                        <x:Null x:Key="Parameters" />
                        <InArgument x:TypeArguments="x:Object" x:Key="Operand">[RollupRuleStep1_2]</InArgument>
                        <OutArgument x:TypeArguments="x:Boolean" x:Key="Result">[RollupRuleStep1_9]</OutArgument>
                      </mxswa:ActivityReference.Arguments>
                    </mxswa:ActivityReference>
            """.Trim()));
        yield return RollNew($"{g} no definition", "");
    }

    /// <summary>Replaces the column of <c>xrmv_calcorder</c> named as <paramref name="column"/>, or adds it.</summary>
    private static void ReplaceOrderColumn(RollTests.Model model, AttributeMetadata column)
    {
        var order = model.Tables[RollTests.Order];
        order.SetAttributes([.. order.Attributes.Where(a => a.LogicalName != column.LogicalName), column]);
    }

    // ---- the column types (S.2h1a, Decisions 3 and 6) --------------------------------------------------------------------

    /// <summary>The option values (declared before <see cref="ColumnTypes"/>, which reads them) of the choice columns: those the definitions compare with and set (<c>picklist-branches</c>).</summary>
    private static readonly int[] ChoiceValues = [100000000, 100000001, 100000002];

    /// <summary>A column of each type of Decision 3's list, and the types whose model hierarchy differs (S.2h1a, Decision 3).</summary>
    private static readonly (string Type, Func<string, AttributeMetadata> Make)[] ColumnTypes =
    [
        ("plain", n => new AttributeMetadata { LogicalName = n }),
        ("text", n => new StringAttributeMetadata { LogicalName = n, MaxLength = 100 }),
        ("memo", n => new MemoAttributeMetadata { LogicalName = n, MaxLength = 2000 }),
        ("whole number", n => new IntegerAttributeMetadata { LogicalName = n }),
        ("big integer", n => new BigIntAttributeMetadata { LogicalName = n }),
        ("decimal", n => new DecimalAttributeMetadata { LogicalName = n, Precision = 2 }),
        ("float", n => new DoubleAttributeMetadata { LogicalName = n }),
        ("currency", n => new MoneyAttributeMetadata { LogicalName = n }),
        ("base currency", n =>
        {
            var money = new MoneyAttributeMetadata { LogicalName = n };
            CalcTests.Set(money, nameof(MoneyAttributeMetadata.IsBaseCurrency), true);
            return money;
        }),
        ("yes/no", n => new BooleanAttributeMetadata { LogicalName = n }),
        ("user local date", n => new DateTimeAttributeMetadata { LogicalName = n, DateTimeBehavior = DateTimeBehavior.UserLocal }),
        ("date only", n => new DateTimeAttributeMetadata { LogicalName = n, DateTimeBehavior = DateTimeBehavior.DateOnly }),
        ("date without behavior", n => new DateTimeAttributeMetadata { LogicalName = n }),
        ("choice", n => new PicklistAttributeMetadata { LogicalName = n, OptionSet = Options(ChoiceValues) }),
        ("choice without option set", n => new PicklistAttributeMetadata { LogicalName = n }),
        ("choice with no options", n => new PicklistAttributeMetadata { LogicalName = n, OptionSet = Options() }),
        ("choices", n => new MultiSelectPicklistAttributeMetadata { LogicalName = n, OptionSet = Options(ChoiceValues) }),
        ("status reason", n => new StatusAttributeMetadata { LogicalName = n, OptionSet = Options(ChoiceValues) }),
        ("status", n => new StateAttributeMetadata { LogicalName = n, OptionSet = Options(ChoiceValues) }),
        ("entity name", n => new EntityNameAttributeMetadata { LogicalName = n }),
        ("lookup", n => TypedLookup(n, null, "account")),
        ("lookup without type", n => { var l = TypedLookup(n, null, "account"); CalcTests.Set(l, nameof(AttributeMetadata.AttributeType), null); return l; }),
        ("customer", n => TypedLookup(n, AttributeTypeCode.Customer, "account", "contact")),
        ("owner", n => TypedLookup(n, AttributeTypeCode.Owner, "systemuser", "team")),
        ("party list", n => TypedLookup(n, AttributeTypeCode.PartyList, "account")),
    ];

    /// <summary>
    /// A constant of the type of <paramref name="column"/>: the <c>CreateCrmType</c> parameters after <c>WorkflowPropertyType.</c>,
    /// and the XAML type literal of its value; null for a type no constant has.
    /// </summary>
    private static (string Parameters, string TypeLiteral)? Constant(AttributeMetadata column) => column switch
    {
        StringAttributeMetadata or MemoAttributeMetadata => ("String, \"a\"", "x:String"),
        IntegerAttributeMetadata or BigIntAttributeMetadata => ("Integer, \"2\"", "x:Int32"),
        DecimalAttributeMetadata => ("Decimal, \"2\"", "x:Decimal"),
        DoubleAttributeMetadata => ("Double, \"2\"", "x:Double"),
        MoneyAttributeMetadata => ("Money, \"2\"", "mxs:Money"),
        BooleanAttributeMetadata => ("Boolean, \"1\"", "x:Boolean"),
        DateTimeAttributeMetadata => ("DateTime, \"2026-01-01T00:00:00Z\"", "s:DateTime"),
        PicklistAttributeMetadata or StatusAttributeMetadata or StateAttributeMetadata => ("OptionSetValue, \"100000001\", \"Picklist\"", "mxs:OptionSetValue"),
        _ => null,
    };

    /// <summary>
    /// <paramref name="xaml"/> with its constant <c>WorkflowPropertyType.</c><paramref name="parameters"/> (whose type literal is
    /// <paramref name="typeLiteral"/>) replaced by the constant of the type of <paramref name="column"/>, when that type has one.
    /// </summary>
    private static string WithConstant(string xaml, string parameters, string typeLiteral, AttributeMetadata column)
    {
        if (Constant(column) is not var (constant, literal)) return xaml;
        var at = xaml.IndexOf($"WorkflowPropertyType.{parameters} }}", StringComparison.Ordinal);
        at.Should().BeGreaterThanOrEqualTo(0, $"the definition holds the constant {parameters}");
        var type = xaml.IndexOf($"Value=\"{typeLiteral}\"", at, StringComparison.Ordinal);
        type.Should().BeGreaterThan(at, $"the constant {parameters} has the type {typeLiteral}");
        return xaml[..at] + $"WorkflowPropertyType.{constant} }}" + xaml[(at + parameters.Length + 23)..type]
            + $"Value=\"{literal}\"" + xaml[(type + typeLiteral.Length + 8)..];
    }

    /// <summary>The steps of <c>trim.xaml</c> between the read of <c>xrmv_name</c> and the set of <c>xrmv_code</c>.</summary>
    private static readonly System.Text.RegularExpressions.Regex TrimSteps = new(
        "<mxswa:GetEntityProperty Attribute=\"xrmv_name\".*</mxswa:ActivityReference>", System.Text.RegularExpressions.RegexOptions.Singleline);

    /// <summary><c>trim.xaml</c> with the set of <c>xrmv_code</c> typed <paramref name="typeLiteral"/>.</summary>
    private static string SetTyped(string xaml, string typeLiteral)
    {
        var set = xaml.IndexOf("<mxswa:SetEntityProperty.TargetType>", StringComparison.Ordinal);
        return xaml[..set] + xaml[set..].Replace("Value=\"x:String\"", $"Value=\"{typeLiteral}\"");
    }

    /// <summary>A definition that sets <c>xrmv_code</c> to the constant of the type of <paramref name="column"/> (<c>trim.xaml</c> when it has none).</summary>
    private static string ConstantXaml(AttributeMetadata column)
    {
        if (Constant(column) is not var (constant, literal)) return Xaml("trim");
        return SetTyped(TrimSteps.Replace(Xaml("trim"), $$"""
            <mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.EvaluateExpression, Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" DisplayName="EvaluateExpression">
              <mxswa:ActivityReference.Arguments>
                <InArgument x:TypeArguments="x:String" x:Key="ExpressionOperator">CreateCrmType</InArgument>
                <InArgument x:TypeArguments="s:Object[]" x:Key="Parameters">[New Object() { Microsoft.Xrm.Sdk.Workflow.WorkflowPropertyType.{{constant}} }]</InArgument>
                <InArgument x:TypeArguments="s:Type" x:Key="TargetType">
                  <mxswa:ReferenceLiteral x:TypeArguments="s:Type" Value="{{literal}}" />
                </InArgument>
                <OutArgument x:TypeArguments="x:Object" x:Key="Result">[SetAttributeValueStep1_1]</OutArgument>
              </mxswa:ActivityReference.Arguments>
            </mxswa:ActivityReference>
            """), literal);
    }

    /// <summary>A definition that sets <c>xrmv_code</c> (of the type literal <paramref name="typeLiteral"/>) to the value of <c>xrmv_t</c>.</summary>
    private static string ReadXaml(string typeLiteral) =>
        SetTyped(TrimSteps.Replace(Xaml("trim"), """
            <mxswa:GetEntityProperty Attribute="xrmv_t" Entity="[InputEntities(&quot;primaryEntity&quot;)]" EntityName="xrmv_calcorder" Value="[SetAttributeValueStep1_2]">
              <mxswa:GetEntityProperty.TargetType>
                <InArgument x:TypeArguments="s:Type">
                  <mxswa:ReferenceLiteral x:TypeArguments="s:Type">
                    <x:Null />
                  </mxswa:ReferenceLiteral>
                </InArgument>
              </mxswa:GetEntityProperty.TargetType>
            </mxswa:GetEntityProperty>
            """).Replace("Value=\"[SetAttributeValueStep1_1]\">", "Value=\"[SetAttributeValueStep1_2]\">"), typeLiteral);

    /// <summary>
    /// The calculated column <c>xrmv_code</c> that takes a value of the type of <paramref name="column"/>: a column of that type when
    /// a calculated column can have it, a whole number for a big integer, a decimal for a float, a choice for a status, else a text column.
    /// </summary>
    private static AttributeMetadata CalculatedOfTypeOf(AttributeMetadata column) => column switch
    {
        StringAttributeMetadata or IntegerAttributeMetadata or DecimalAttributeMetadata or MoneyAttributeMetadata or BooleanAttributeMetadata
            or DateTimeAttributeMetadata or PicklistAttributeMetadata => column,
        BigIntAttributeMetadata => new IntegerAttributeMetadata { LogicalName = column.LogicalName },
        DoubleAttributeMetadata => new DecimalAttributeMetadata { LogicalName = column.LogicalName, Precision = 2 },
        StatusAttributeMetadata or StateAttributeMetadata => new PicklistAttributeMetadata { LogicalName = column.LogicalName, OptionSet = Options(ChoiceValues) },
        _ => new StringAttributeMetadata { LogicalName = column.LogicalName, MaxLength = 100 },
    };

    /// <summary>A formula that gives a value of the type of <paramref name="column"/>, read from <c>xrmv_fxorder</c>'s columns.</summary>
    private static string FormulaGiving(AttributeMetadata column) => column switch
    {
        StringAttributeMetadata or MemoAttributeMetadata => "Upper(xrmv_code)",
        DoubleAttributeMetadata => "Float(xrmv_qty)",
        BooleanAttributeMetadata => "IsBlank(xrmv_qty)",
        DateTimeAttributeMetadata { DateTimeBehavior: { } behavior } when behavior.Equals(DateTimeBehavior.DateOnly) => "xrmv_duedate",
        DateTimeAttributeMetadata => "xrmv_startedon",
        _ => "xrmv_qty + 1",
    };

    /// <summary>
    /// The formula column <c>xrmv_fx</c> that takes a value of the type of <paramref name="column"/>: a column of that type when a
    /// formula column can have it, a decimal one for a big integer, else a text column.
    /// </summary>
    private static AttributeMetadata FormulaOfTypeOf(AttributeMetadata column) => column switch
    {
        StringAttributeMetadata or IntegerAttributeMetadata or DecimalAttributeMetadata or DoubleAttributeMetadata or BooleanAttributeMetadata
            or DateTimeAttributeMetadata => column,
        BigIntAttributeMetadata => new DecimalAttributeMetadata { LogicalName = column.LogicalName, Precision = 2 },
        _ => new StringAttributeMetadata { LogicalName = column.LogicalName, MaxLength = 200 },
    };

    /// <summary>
    /// <paramref name="column"/> as a computed column of <paramref name="sourceType"/> defined by <paramref name="definition"/>; a type
    /// that has no <c>FormulaDefinition</c> is left without one.
    /// </summary>
    private static AttributeMetadata Computed(AttributeMetadata column, int sourceType, string definition)
    {
        column.SourceType = sourceType;
        if (column.GetType().GetProperty("FormulaDefinition") is not null) ComputedColumnRulesSdk.SetFormula(column, definition);
        return column;
    }

    private static IEnumerable<Case> Types()
    {
        const string g = "types";
        foreach (var (type, make) in ColumnTypes)
        {
            // A calculated column of the type set to a constant of the type, one reading a column of the type, one comparing it with a
            // constant of its type, and one reading a parent through it.
            yield return Order($"{g} calculated column of type {type}", () =>
            {
                var column = make("xrmv_code");
                return Computed(column, ComputedColumnRules.Calculated, ConstantXaml(column));
            });
            yield return Order($"{g} calculated column reading {type}", () =>
            {
                var result = CalculatedOfTypeOf(make("xrmv_code"));
                return CalcTests.Calculated(result, ReadXaml(Constant(result)!.Value.TypeLiteral));
            }, () => make("xrmv_t"));
            yield return Order($"{g} calculated column comparing {type}", () => CalcTests.Calculated(CalcTests.Tier(), WithConstant(
                Xaml("picklist-branches").Replace("Attribute=\"xrmv_status\" Entity", "Attribute=\"xrmv_t\" Entity"),
                "OptionSetValue, \"100000001\", \"Picklist\"", "mxs:OptionSetValue", make("xrmv_t"))), () => make("xrmv_t"));
            yield return Calc($"{g} calculated column reading a parent through {type}", () => new CalcTests.Model(
                [CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_label", MaxLength = 200 }, Xaml("concat-related"))],
                orderColumns: OrderColumnsWith(make("xrmv_accountid"))), "xrmv_label");
            // The calculated translator called directly with a text value, on a column of the type: the result-type test of every
            // type, those whose columns have no FormulaDefinition included (S.2h1a, Decision 6).
            yield return new($"{g} calculated translator setting text to a column of type {type}", Call.CalculatedStatic, () => new Setup(
                [.. new CalcTests.Model([make("xrmv_code")]).Tables.Values], CalcOrder, "xrmv_code", Formula: Xaml("trim")));

            // A formula column of the type, one reading a column of the type, and one reading a parent through it.
            yield return FxOn($"{g} formula column of type {type}", () =>
            {
                var column = make("xrmv_fx");
                return new FxTests.Model(Computed(column, ComputedColumnRules.Formula, FormulaGiving(column)));
            }, "xrmv_fx");
            yield return FxOn($"{g} formula column reading {type}", () => new FxTests.Model(make("xrmv_t"),
                FxTests.Formula(new BooleanAttributeMetadata { LogicalName = "xrmv_fx" }, "IsBlank(xrmv_t)")), "xrmv_fx");
            yield return FxOn($"{g} formula column reading the value of {type}", () => new FxTests.Model(make("xrmv_t"),
                FxTests.Formula(FormulaOfTypeOf(make("xrmv_fx")), "xrmv_t")), "xrmv_fx");
            yield return FxOn($"{g} formula column reading a parent through {type}", () =>
            {
                var model = new FxTests.Model(FxTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_fx", MaxLength = 200 }, "xrmv_accountid.name"));
                var order = model.Tables[FxOrder];
                order.SetAttributes([.. order.Attributes.Where(a => a.LogicalName != "xrmv_accountid"), make("xrmv_accountid")]);
                return model;
            }, "xrmv_fx");
            // The formula translator called directly on a column of the type: the column-type test of every type.
            yield return new($"{g} formula translator on a column of type {type}", Call.FormulaStatic, () =>
            {
                var column = make("xrmv_fx");
                return new Setup([.. new FxTests.Model(column).Tables.Values], FxOrder, "xrmv_fx", Formula: FormulaGiving(column));
            });

            // A rollup column of the type, a filter on a column of the type with a constant of its type, and related rows through a
            // column of the type.
            yield return Roll($"{g} rollup column of type {type}", "xrmv_new", null,
                () => Computed(make("xrmv_new"), RollupColumns.Rollup, RollTests.Real("xrmv_ordercount")));
            yield return RollNew($"{g} rollup filter on {type}", WithConstant(
                RollTests.Real("xrmv_ordertotal").Replace("Attribute=\"xrmv_status\"", "Attribute=\"xrmv_t\""),
                "OptionSetValue, \"2\", \"Picklist\"", "mxs:OptionSetValue", make("xrmv_t")),
                change: m => ReplaceOrderColumn(m, make("xrmv_t")));
            yield return RollNew($"{g} rollup through {type}", RollTests.Real("xrmv_ordercount"), change: m => ReplaceOrderColumn(m, make("xrmv_accountid")));
        }

        // A table without columns, and one without relationships (S.2h1a, Decision 6).
        yield return Calc($"{g} calculated column reading a parent table without columns", () =>
        {
            var model = new CalcTests.Model([CalcTests.Calculated(new StringAttributeMetadata { LogicalName = "xrmv_label", MaxLength = 200 }, Xaml("concat-related"))]);
            model.Tables["account"] = new EntityMetadata { LogicalName = "account" };
            return model;
        }, "xrmv_label");
        yield return FxOn($"{g} formula column reading a parent table without columns", () =>
        {
            var model = new FxTests.Model(FxTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_fx", MaxLength = 200 }, "xrmv_accountid.name"));
            model.Tables["account"] = new EntityMetadata { LogicalName = "account" };
            return model;
        }, "xrmv_fx");
        yield return RollNew($"{g} rollup over a table without columns", RollTests.Real("xrmv_ordercount"),
            change: m => m.Tables[RollTests.Order] = new EntityMetadata { LogicalName = RollTests.Order });
        yield return FxOn($"{g} formula column of a table without relationships", () => WithNavigation(null,
            FxTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_fx", MaxLength = 200 }, "xrmv_AccountId.name")), "xrmv_fx");
        yield return FxOn($"{g} formula column of a table with no relationship", () =>
        {
            var model = WithNavigation(null, FxTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_fx", MaxLength = 200 }, "xrmv_AccountId.name"));
            model.Tables[FxOrder].SetRelationships([], []);
            return model;
        }, "xrmv_fx");
        yield return FxOn($"{g} formula column reading a lookup as a value", () => new FxTests.Model(
            FxTests.Formula(new StringAttributeMetadata { LogicalName = "xrmv_fx", MaxLength = 200 }, "xrmv_accountid")), "xrmv_fx");
        yield return Order($"{g} calculated column comparing a user local date with a date without behavior", () => CalcTests.Calculated(
            new IntegerAttributeMetadata { LogicalName = "xrmv_age" }, DiffOnShipDate().Replace("xrmv_shipdate", "xrmv_nobehavior")),
            () => new DateTimeAttributeMetadata { LogicalName = "xrmv_nobehavior" });
        yield return Order($"{g} calculated column comparing a date without behavior with a date only one", () => CalcTests.Calculated(
            new IntegerAttributeMetadata { LogicalName = "xrmv_age" }, DiffOnShipDate().Replace("Attribute=\"xrmv_orderdate\"", "Attribute=\"xrmv_nobehavior\"")),
            () => new DateTimeAttributeMetadata { LogicalName = "xrmv_nobehavior" });
        yield return Order($"{g} calculated column of a date without behavior reading a date only one", () => CalcTests.Calculated(
            new DateTimeAttributeMetadata { LogicalName = "xrmv_followup" },
            Xaml("conditional-dates").Replace(">AddDays<", ">AddHours<").Replace("Attribute=\"xrmv_orderdate\"", "Attribute=\"xrmv_shipdate\"")));
    }
}
