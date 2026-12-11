using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Records;
using Record = Xrmd.Model.Records.Record;
using S = Xrmd.Metadata.WorkflowSchema;

namespace Xrmd.Workflows.Tests;

/// <summary>
/// The twin pin of the <c>workflow</c> row's reads and writes (S.2h1c, Decision 7): what <see cref="WorkflowStore"/> reads from a corpus
/// of model records and of SDK entities (the pipeline hook's Target), and the record it writes for a corpus of rows, written once to
/// <c>tests/fixtures/workflow-store-twin/rows.txt</c> and compared on every later run. A record is read with
/// <see cref="WorkflowStore.FromRecord"/>; an entity with the store's <c>FromEntity(Entity)</c> when it has one, else with
/// <c>FromRecord</c> of the entity's model record; a row is written with the store's <c>ToRecord(WorkflowRow)</c> when it has one, else
/// with <c>ToEntity(WorkflowRow)</c> read in as a model record. So the test compiles and reads the same whichever types the store takes.
/// It is a twin pin of the store, not a golden of a stored or wire format.
/// </summary>
public sealed class WorkflowStoreTwinTests
{
    private const string TwinDirectory = "workflow-store-twin";

    private const BindingFlags StaticMembers = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Guid RowId = new("5c2e1c00-0000-4000-8000-000000000001");
    private static readonly Guid UserId = new("5c2e1c00-0000-4000-8000-000000000002");
    private static readonly Guid TeamId = new("5c2e1c00-0000-4000-8000-000000000003");
    private static readonly Guid UnitId = new("5c2e1c00-0000-4000-8000-000000000004");
    private static readonly Guid ParentId = new("5c2e1c00-0000-4000-8000-000000000005");
    private static readonly Guid ActiveId = new("5c2e1c00-0000-4000-8000-000000000006");
    private static readonly Guid MessageId = new("5c2e1c00-0000-4000-8000-000000000007");

    private const string Xaml = "<Activity x:Class=\"XrmWorkflow\" xmlns=\"http://schemas.microsoft.com/netfx/2009/xaml/activities\">\n  <mxswa:Workflow />\n</Activity>";

    [Fact]
    public void Rows_are_todays()
    {
        var text = new StringBuilder();
        foreach (var (name, record) in Records())
            Section(text, "record: " + name, () => Row(WorkflowStore.FromRecord(record)));
        foreach (var (name, entity) in Entities())
            Section(text, "entity: " + name, () => Row(FromEntity(entity)));
        foreach (var (name, row) in Rows())
            Section(text, "row: " + name, () => Columns(ToRecord(row)));
        AssertTwin("rows.txt", text.ToString());
    }

    /// <summary>
    /// The row and the store on the model (S.2h1c, Decisions 2 and 3): the properties of <see cref="WorkflowRow"/> and the members of
    /// <see cref="WorkflowStore"/> and of its nested types, compiler-generated ones and constructor parameters included, name no type of
    /// an SDK namespace, generic arguments included; and the source files <c>WorkflowRow.cs</c> and <c>WorkflowStore.cs</c> use no SDK
    /// namespace outside comments and string literals (the rule of <c>SdkUsageTests</c>).
    /// </summary>
    [Fact]
    public void Row_and_store_name_no_sdk_type()
    {
        var found = SdkTypesNamedBy(typeof(WorkflowRow));
        found.AddRange(SdkTypesNamedBy(typeof(WorkflowStore)));
        foreach (var file in new[] { "WorkflowRow.cs", "WorkflowStore.cs" })
        {
            var code = WithoutComments(File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Xrmd.Workflows", file)));
            if (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code))
                found.Add($"{file}: uses an SDK namespace");
        }
        found.Should().BeEmpty();
    }

    /// <summary>
    /// The activation on the model (S.2h1c, Decision 5): the members of <see cref="WorkflowActivation"/> and of its nested types,
    /// compiler-generated ones and constructor parameters included, name no type of an SDK namespace, generic arguments included; and
    /// the source file <c>WorkflowActivation.cs</c> uses no SDK namespace and no <c>Xrmd.Metadata.Sdk</c> outside comments and string
    /// literals.
    /// </summary>
    [Fact]
    public void Activation_names_no_sdk_type()
    {
        var found = SdkTypesNamedBy(typeof(WorkflowActivation));
        var code = WithoutComments(File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Xrmd.Workflows", "WorkflowActivation.cs")));
        if (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code))
            found.Add("WorkflowActivation.cs: uses an SDK namespace");
        if (MetadataSdk.IsMatch(code))
            found.Add("WorkflowActivation.cs: uses Xrmd.Metadata.Sdk");
        found.Should().BeEmpty();
    }

    // The SDK views of the metadata (Xrmd.Metadata.Sdk), by a using or a qualified name.
    private static readonly Regex MetadataSdk = new(@"\bXrmd\.Metadata\.Sdk\b", RegexOptions.CultureInvariant);

    private const string SdkNamespace = @"(?:Microsoft\.(?:Xrm|Crm)\.Sdk|Microsoft\.PowerPlatform\.Dataverse)";

    // using X; global using X; using A = X...; using static X...; each optionally with global:: (the rule of SdkUsageTests).
    private static readonly Regex SdkUsing = new(
        @"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:@?\w+\s*=\s*)?(?:global::)?" + SdkNamespace + @"\b",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    // A fully qualified member of an SDK namespace anywhere in the code (the rule of SdkUsageTests).
    private static readonly Regex SdkQualifiedName = new(@"\b" + SdkNamespace + @"\.[A-Z]", RegexOptions.CultureInvariant);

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

    // ---- the corpora ---------------------------------------------------------------------------------------------------------

    /// <summary>Every column <c>FromEntity</c> reads, set with the stored types: options, references with a name, an XAML, a list.</summary>
    private static IEnumerable<(string Name, object? Value)> FullColumns(bool sdk)
    {
        object Option(int value) => sdk ? new OptionSetValue(value) : new ChoiceValue(value);
        object Reference(string table, Guid id, string? name) => sdk
            ? new EntityReference(table, id) { Name = name }
            : new RecordReference { LogicalName = table, Id = id, Name = name };
        yield return (S.Name, "Full draft");
        yield return (S.Description, "Every column set");
        yield return (S.UniqueName, "new_FullDraft");
        yield return (S.CategoryColumn, Option(0));
        yield return (S.ModeColumn, Option(1));
        yield return (S.ScopeColumn, Option(4));
        yield return (S.TypeColumn, Option(1));
        yield return (S.PrimaryEntity, "account");
        yield return (S.Xaml, Xaml);
        yield return (S.TriggerOnCreate, true);
        yield return (S.TriggerOnDelete, true);
        yield return (S.TriggerOnUpdateAttributeList, "name,creditlimit");
        yield return (S.CreateStage, Option(40));
        yield return (S.UpdateStage, Option(20));
        yield return (S.DeleteStage, Option(20));
        yield return (S.RunAsColumn, Option(0));
        yield return (S.ProcessTriggerScope, Option(2));
        yield return (S.Rank, 7);
        yield return (S.OnDemand, true);
        yield return (S.Subprocess, true);
        yield return (S.AsyncAutoDelete, true);
        yield return (S.SyncWorkflowLogOnFailure, true);
        yield return (S.IsTransacted, false);
        yield return (S.InputParameters, "<Parameters />");
        yield return (S.IntroducedVersion, "1.0.0.0");
        yield return (S.IsCustomizable, false);
        yield return ("statecode", Option(0));
        yield return ("statuscode", Option(1));
        yield return ("ownerid", Reference("team", TeamId, "Owning team"));
        yield return ("owningbusinessunit", Reference("businessunit", UnitId, "Root unit"));
        yield return (S.ParentWorkflowId, Reference(S.Table, ParentId, "Parent"));
        yield return (S.ActiveWorkflowId, Reference(S.Table, ActiveId, "Active"));
        yield return (S.SdkMessageId, Reference("sdkmessage", MessageId, "new_FullDraft"));
        yield return (S.UnsupportedStepsColumn, "Step 1: not run\nStep 2: not run");
    }

    /// <summary>One corpus, as model values (<paramref name="sdk"/> false) or SDK values: name and columns in order.</summary>
    private static IEnumerable<(string Name, IReadOnlyList<(string Column, object? Value)> Columns)> Corpus(bool sdk)
    {
        object Option(int value) => sdk ? new OptionSetValue(value) : new ChoiceValue(value);
        yield return ("a full Draft definition", FullColumns(sdk).ToList());
        yield return ("an empty record", []);
        yield return ("an update list of spaces", [(S.TriggerOnUpdateAttributeList, "   ")]);
        yield return ("an empty update list", [(S.TriggerOnUpdateAttributeList, "")]);
        yield return ("istransacted and iscustomizable absent", [(S.Name, "Absent flags")]);
        yield return ("istransacted and iscustomizable false", [(S.IsTransacted, false), (S.IsCustomizable, false)]);
        yield return ("every column null", FullColumns(sdk).Select(c => (c.Name, (object?)null)).ToList());
        yield return ("an activation of an action", [
            (S.CategoryColumn, Option(3)), (S.TypeColumn, Option(2)), ("statecode", Option(1)), ("statuscode", Option(2)),
        ]);
        yield return ("category as Int32 3", [(S.CategoryColumn, 3)]);
        yield return ("ondemand as String \"true\"", [(S.OnDemand, "true")]);
        yield return ("rank as Int64 1", [(S.Rank, 1L)]);
        yield return ("ownerid as Guid", [("ownerid", UserId)]);
        yield return ("parentworkflowid as String", [(S.ParentWorkflowId, ParentId.ToString("D"))]);
        // One value of another type for every other column the row reads (and statuscode, which it does not read).
        foreach (var (column, full) in FullColumns(sdk))
        {
            if (column == S.CategoryColumn || column == "ownerid") continue;
            (string Label, object Value) wrong = full switch
            {
                _ when column == S.ActiveWorkflowId => ("String", ActiveId.ToString("D")),
                _ when column == S.Rank => ("String \"1\"", "1"),
                EntityReference or RecordReference => ("Guid", UnitId),
                _ => ("Int32 1", 1),
            };
            yield return ($"{column} as {wrong.Label}", [(column, wrong.Value)]);
        }
    }

    private static IEnumerable<(string Name, Record Record)> Records()
    {
        foreach (var (name, columns) in Corpus(sdk: false))
        {
            var record = new Record(S.Table, RowId);
            foreach (var (column, value) in columns) record[column] = value;
            yield return (name, record);
        }
        yield return ("rank as MoneyValue", new Record(S.Table, RowId) { [S.Rank] = new MoneyValue(5m) });
        yield return ("mode as ChoiceValues", new Record(S.Table, RowId) { [S.ModeColumn] = new ChoiceValues { new(1) } });
    }

    private static IEnumerable<(string Name, Entity Entity)> Entities()
    {
        foreach (var (name, columns) in Corpus(sdk: true))
        {
            var entity = new Entity(S.Table, RowId);
            foreach (var (column, value) in columns) entity[column] = value;
            yield return (name, entity);
        }
        yield return ("rank as Money", new Entity(S.Table, RowId) { [S.Rank] = new Money(5m) });
        yield return ("mode as OptionSetValueCollection", new Entity(S.Table, RowId) { [S.ModeColumn] = new OptionSetValueCollection { new(1) } });
        yield return ("without an id", new Entity(S.Table) { [S.Name] = "No id" });
    }

    private static IEnumerable<(string Name, WorkflowRow Row)> Rows()
    {
        yield return ("a default row", new WorkflowRow());
        yield return ("a full row owned by a team", WithOwner(new WorkflowRow
        {
            Id = RowId, Name = "Full row", Description = "Every member set", Mode = 1, Category = 0, Scope = 4, Type = 1,
            UniqueName = "new_FullRow", PrimaryEntity = "account", Xaml = Xaml, TriggerOnCreate = true, TriggerOnDelete = true,
            TriggerOnUpdateAttributes = "name,creditlimit", CreateStage = 40, UpdateStage = 20, DeleteStage = 20, RunAs = 0, Rank = 7,
            OnDemand = true, Subprocess = true, AsyncAutoDelete = true, SyncWorkflowLogOnFailure = true, IsTransacted = false,
            InputParameters = "<Parameters />", IntroducedVersion = "1.0.0.0", IsCustomizable = false, StateCode = 0,
            OwningBusinessUnitId = UnitId, UnsupportedSteps = "Step 1: not run", ProcessTriggerScope = 2, EntityScopeRule = true,
        }, "team", TeamId, "Owning team"));
        yield return ("an activation", WithOwner(new WorkflowRow
        {
            Id = ActiveId, Name = "Activation", Category = 0, Mode = 0, Type = (int)S.Type.Activation, PrimaryEntity = "account", Xaml = Xaml,
            StateCode = S.ActivatedState, ParentWorkflowId = ParentId, TriggerOnCreate = true,
        }, "systemuser", UserId, "A user"));
        yield return ("an activated definition", new WorkflowRow
        {
            Id = ParentId, Name = "Activated", Category = 0, Mode = 0, PrimaryEntity = "account", Xaml = Xaml, StateCode = S.ActivatedState,
            ActiveWorkflowId = ActiveId,
        });
        yield return ("an action with its message", new WorkflowRow
        {
            Id = RowId, Name = "Action", Category = 3, Mode = 1, UniqueName = "new_Act", PrimaryEntity = "none", Xaml = Xaml,
            SdkMessageId = MessageId,
        });
    }

    // ---- the dispatch (S.2h1c, Decision 7) -----------------------------------------------------------------------------------

    /// <summary>
    /// <paramref name="row"/> owned by <paramref name="table"/> <paramref name="id"/> named <paramref name="name"/>, the owner built as
    /// the type <see cref="WorkflowRow.OwnerId"/> has (an <c>EntityReference</c> or a <c>RecordReference</c>) (S.2h1c, Decision 2).
    /// </summary>
    private static WorkflowRow WithOwner(WorkflowRow row, string table, Guid id, string? name)
    {
        var property = typeof(WorkflowRow).GetProperty(nameof(WorkflowRow.OwnerId))!;
        var owner = Activator.CreateInstance(Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType)!;
        owner.GetType().GetProperty("LogicalName")!.SetValue(owner, table);
        owner.GetType().GetProperty("Id")!.SetValue(owner, id);
        owner.GetType().GetProperty("Name")!.SetValue(owner, name);
        var copy = row with { };
        property.SetValue(copy, owner);
        return copy;
    }

    /// <summary>The row of an SDK entity: the store's <c>FromEntity(Entity)</c> when it has one, else <c>FromRecord</c> of its model record.</summary>
    private static WorkflowRow FromEntity(Entity entity) =>
        typeof(WorkflowStore).GetMethod("FromEntity", StaticMembers, [typeof(Entity)]) is { } fromEntity
            ? (WorkflowRow)Invoke(fromEntity, entity)!
            : WorkflowStore.FromRecord(entity.ToModel());

    /// <summary>The record the store writes for a row: its <c>ToRecord(WorkflowRow)</c> when it has one, else <c>ToEntity</c> read in.</summary>
    private static Record ToRecord(WorkflowRow row) =>
        typeof(WorkflowStore).GetMethod("ToRecord", StaticMembers, [typeof(WorkflowRow)]) is { } toRecord
            ? (Record)Invoke(toRecord, row)!
            : ((Entity)Invoke(typeof(WorkflowStore).GetMethod("ToEntity", StaticMembers, [typeof(WorkflowRow)])!, row)!).ToModel();

    private static object? Invoke(MethodInfo method, object argument)
    {
        try
        {
            return method.Invoke(null, [argument]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    // ---- text ----------------------------------------------------------------------------------------------------------------

    private static void Section(StringBuilder text, string name, Func<string> body)
    {
        text.Append("=== ").Append(name).Append(" ===\n");
        try
        {
            text.Append(body());
        }
        catch (Exception ex)
        {
            text.Append("exception: ").Append(ex.GetType().FullName).Append(": ").Append(OneLine(ex.Message)).Append('\n');
        }
    }

    /// <summary>The row's members in declaration order, each with its CLR type; the owner as its reference.</summary>
    private static string Row(WorkflowRow row)
    {
        var text = new StringBuilder();
        foreach (var property in typeof(WorkflowRow).GetProperties(BindingFlags.Instance | BindingFlags.Public).OrderBy(p => p.MetadataToken))
        {
            var value = property.GetValue(row);
            text.Append(property.Name).Append(": ")
                .Append(property.Name == nameof(WorkflowRow.OwnerId) ? Owner(value) : Value(value)).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>The owner as <c>reference {logical name} {id} name {name}</c> (its CLR type changes by design) (S.2h1c, Decision 2).</summary>
    private static string Owner(object? owner)
    {
        if (owner is null) return "null";
        var type = owner.GetType();
        string? Read(string name) => type.GetProperty(name)!.GetValue(owner) is { } v ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
        var ownerName = Read("Name");
        return $"reference {Read("LogicalName")} {Read("Id")} name {(ownerName is null ? "null" : Quote(ownerName))}";
    }

    /// <summary>A record column by column in order: <c>{name}: {CLR type} {value}</c>.</summary>
    private static string Columns(Record record)
    {
        var text = new StringBuilder("record ").Append(record.LogicalName).Append(' ').Append(record.Id.ToString("D")).Append('\n');
        foreach (var (name, value) in record.Attributes) text.Append("  ").Append(name).Append(": ").Append(Value(value)).Append('\n');
        return text.ToString();
    }

    private static string Value(object? value) => value switch
    {
        null => "null",
        string s => "String " + Quote(s),
        bool b => "Boolean " + (b ? "true" : "false"),
        Guid g => "Guid " + g.ToString("D"),
        ChoiceValue c => "ChoiceValue " + c.Value.ToString(CultureInfo.InvariantCulture),
        RecordReference r => $"RecordReference {r.LogicalName} {r.Id:D} name {(r.Name is null ? "null" : Quote(r.Name))}",
        IFormattable f => value.GetType().Name + " " + f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name + " " + value,
    };

    private static string Quote(string text) => "\"" + OneLine(text).Replace("\"", "\\\"") + "\"";

    private static string OneLine(string text) => text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>
    /// Compares <paramref name="text"/> with <c>tests/fixtures/workflow-store-twin/{name}</c>: a missing file is written once and the
    /// test fails; an existing file is never rewritten.
    /// </summary>
    private static void AssertTwin(string name, string text)
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "fixtures", TwinDirectory, name);
        var actual = Encoding.UTF8.GetBytes(text);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(actual);
            Assert.Fail($"twin file {name} written, review and commit");
        }

        // Compare as text first: a difference is readable; then the bytes.
        var because = $"tests/fixtures/{TwinDirectory}/{name} is a twin pin and never changes";
        text.Should().Be(Encoding.UTF8.GetString(File.ReadAllBytes(path)), because);
        actual.Should().Equal(File.ReadAllBytes(path), because);
    }
}
