using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Model.Records;
using Xrmd.Pipeline;
using Xrmd.Workflows.Background;
using Xrmd.Workflows.Engine;
using Xrmd.Workflows.Xaml;
using static Xrmd.Workflows.Xaml.ValueExpr;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Workflows.Tests;

/// <summary>
/// The twin pin of the values of a workflow run (S.2h1d, Decision 14): <c>tests/fixtures/workflow-engine-twin/values.txt</c>, written
/// on the code before the engine moves from the Microsoft SDK types onto xrmverse's model types. A corpus of step values
/// (<see cref="ExpressionEvaluator"/>), of conditions (<see cref="ConditionEvaluator"/>) and of job variables
/// (<see cref="WorkflowJobState"/>), each with its result or its fault. The columns the values read and the run's variables are given
/// as SDK values while <see cref="WorkflowRun.Primary"/> is an SDK reference, and as their <see cref="SdkRecords.ValueToModel"/> once it
/// is a model reference; every value is written by its kind, so that an SDK value and its model twin give the same text. A missing
/// file is written once and the test fails; an existing file is never rewritten. A twin pin of the engine, not a golden of a stored or
/// wire format.
/// </summary>
public sealed class WorkflowEngineTwinTests
{
    private const string TwinDirectory = "workflow-engine-twin";
    private const string Ref = "Microsoft.Xrm.Sdk.EntityReference", Coll = "Microsoft.Xrm.Sdk.EntityCollection";
    private const string MoneyType = "Microsoft.Xrm.Sdk.Money", OptionType = "Microsoft.Xrm.Sdk.OptionSetValue";

    private static readonly Guid AccountId = new("6f0c7a3e-2b1d-4c5e-9f8a-0d1e2f3a4b5c");
    private static readonly Guid ParentId = new("6f0c7a3e-2b1d-4c5e-9f8a-0d1e2f3a4b5d");
    private static readonly Guid OtherId = new("6f0c7a3e-2b1d-4c5e-9f8a-0d1e2f3a4b5e");
    private static readonly Guid Activation = new("6d1bd6c2-0b1f-4a3e-9d43-2f9c0a5c1e01");
    private static readonly DateTime Now = new(2026, 11, 13, 9, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Due = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>True once <see cref="WorkflowRun.Primary"/> is a model reference: the values are then given as their model twins.</summary>
    private static readonly bool OnModel = typeof(WorkflowRun).GetProperty(nameof(WorkflowRun.Primary))!.PropertyType != typeof(EntityReference);

    private static readonly RecordRef.Primary Primary = new();

    /// <summary>The columns of the primary record, as SDK values.</summary>
    private static Dictionary<string, object?> PrimaryColumns() => new()
    {
        ["name"] = "Contoso",
        ["count"] = 3,
        ["big"] = 5L,
        ["amount"] = 2.5m,
        ["ratio"] = 1.5d,
        ["revenue"] = new Money(10.25m),
        ["status"] = new OptionSetValue(3),
        ["due"] = Due,
        ["flag"] = true,
        ["key"] = OtherId,
        ["parentaccountid"] = new EntityReference("account", ParentId) { Name = "Parent Ltd" },
        ["primarycontactid"] = new EntityReference("contact", OtherId),
        ["empty"] = null,
        ["maxint"] = int.MaxValue,
        ["maxdecimal"] = decimal.MaxValue,
        ["maxdouble"] = double.MaxValue,
        ["maxdate"] = DateTime.MaxValue,
        ["maxmoney"] = new Money(decimal.MaxValue),
        ["tags"] = new OptionSetValueCollection { new(1), new(2) },
    };

    /// <summary>The columns of the record the lookup <c>parentaccountid</c> points to, as SDK values.</summary>
    private static Dictionary<string, object?> ParentColumns() => new() { ["name"] = "Parent Ltd", ["revenue"] = new Money(7m) };

    /// <summary>The run's variables, as SDK values (a local date is the local time of a fixed instant, so that it reads the same on every machine).</summary>
    private static Dictionary<string, object?> Variables() => new()
    {
        ["text"] = "Contoso",
        ["upper"] = "CONTOSO",
        ["part"] = "TOS",
        ["emptytext"] = "",
        ["int3"] = 3,
        ["long2"] = 2L,
        ["dec3"] = 3m,
        ["dec10"] = 10.25m,
        ["dbl15"] = 1.5d,
        ["money10"] = new Money(10.25m),
        ["option3"] = new OptionSetValue(3),
        ["dueutc"] = Due,
        ["dueunspecified"] = DateTime.SpecifyKind(Due, DateTimeKind.Unspecified),
        ["duelocal"] = Due.ToLocalTime(),
        ["later"] = Due.AddDays(2),
        ["yes"] = true,
        ["no"] = false,
        ["ref1"] = new EntityReference("account", AccountId) { Name = "Contoso" },
        ["ref1other"] = new EntityReference("contact", AccountId),
        ["ref2"] = new EntityReference("account", OtherId),
        ["guid1"] = AccountId,
        ["null"] = null,
        ["record"] = new Entity("account", AccountId) { ["name"] = "Contoso" },
        ["CreateStep1_localParameter"] = new EntityReference("task", OtherId),
        ["outputs"] = new Dictionary<string, object?>
        {
            ["Total"] = 3m, ["Account"] = new EntityReference("account", ParentId) { Name = "Parent Ltd" }, ["Status"] = new OptionSetValue(2),
        },
    };

    /// <summary>A value as the run holds it: the SDK value, or its model twin once the run is on the model.</summary>
    private static object? V(object? sdk) => !OnModel ? sdk : sdk is IDictionary<string, object?> outputs
        ? outputs.ToDictionary(o => o.Key, o => SdkRecords.ValueToModel(o.Value), StringComparer.Ordinal)
        : SdkRecords.ValueToModel(sdk);

    /// <summary>
    /// A run of the corpus: its <see cref="WorkflowRun.Primary"/> built as the type the property has (an <c>EntityReference</c> or a
    /// <c>RecordReference</c>), a fixed <see cref="WorkflowRun.Now"/> and the variables given.
    /// </summary>
    private static WorkflowRun Run(Dictionary<string, object?>? variables = null)
    {
        var run = Activator.CreateInstance<WorkflowRun>();
        void Set(string name, object? value) => typeof(WorkflowRun).GetProperty(name)!.SetValue(run, value);
        Set(nameof(WorkflowRun.Workflow), new WorkflowRow { Name = "Values twin" });
        Set(nameof(WorkflowRun.Primary), Reference(typeof(WorkflowRun).GetProperty(nameof(WorkflowRun.Primary))!.PropertyType, "account", AccountId, null));
        Set(nameof(WorkflowRun.Caller), Caller.Internal);
        Set(nameof(WorkflowRun.Invocation), new InvocationContext(Caller.Internal, Guid.Empty, 1, null, null, Guid.Empty));
        Set(nameof(WorkflowRun.Now), Now);
        foreach (var (name, value) in variables ?? Variables()) run.Variables[name] = V(value);
        return run;
    }

    /// <summary>A reference of <paramref name="type"/> (an <c>EntityReference</c> or a <c>RecordReference</c>).</summary>
    private static object Reference(Type type, string table, Guid id, string? name)
    {
        var reference = Activator.CreateInstance(Nullable.GetUnderlyingType(type) ?? type)!;
        reference.GetType().GetProperty("LogicalName")!.SetValue(reference, table);
        reference.GetType().GetProperty("Id")!.SetValue(reference, id);
        reference.GetType().GetProperty("Name")!.SetValue(reference, name);
        return reference;
    }

    private static Func<RecordRef, string, CancellationToken, Task<object?>> Reader()
    {
        var primary = PrimaryColumns();
        var parent = ParentColumns();
        return (record, attribute, _) => Task.FromResult(V(record switch
        {
            RecordRef.Primary => primary.GetValueOrDefault(attribute),
            RecordRef.Related { LookupAttribute: "parentaccountid" } => parent.GetValueOrDefault(attribute),
            _ => null,
        }));
    }

    [Fact]
    public async Task Values_are_todays()
    {
        var file = new StringBuilder();

        foreach (var (name, e) in Expressions())
        {
            file.Append("=== value: ").Append(name).Append(" ===\n");
            try
            {
                file.Append(Value(await ExpressionEvaluator.Evaluate(e, Reader(), Run(), CancellationToken.None))).Append('\n');
            }
            catch (Exception ex)
            {
                file.Append("fault: ").Append(Fault(ex)).Append('\n');
            }
        }

        foreach (var (name, c) in Conditions())
        {
            file.Append("=== condition: ").Append(name).Append(" ===\n");
            try
            {
                file.Append(await ConditionEvaluator.EvaluateAsync(c, Reader(), Run(), CancellationToken.None) ? "true" : "false").Append('\n');
            }
            catch (Exception ex)
            {
                file.Append("fault: ").Append(Fault(ex)).Append('\n');
            }
        }

        foreach (var (name, data) in JobStates()) file.Append("=== job state: ").Append(name).Append(" ===\n").Append(data());

        AssertTwin("values.txt", file.ToString());
    }

    /// <summary>
    /// The engine, its values, the hooks, <c>ExecuteWorkflow</c>, the job state and the activity host's entry on the model (S.2h1d,
    /// Decisions 2, 3, 5, 8, 9 and 10): the members of these types and of their nested types, compiler-generated ones and constructor
    /// parameters included, name no type of an SDK namespace, generic arguments included; and their source files use no SDK namespace
    /// outside comments and string literals (the rules of <c>WorkflowStoreTwinTests</c> and <c>SdkUsageTests</c>).
    /// </summary>
    [Fact]
    public void Engine_and_hooks_name_no_sdk_type()
    {
        var types = new[]
        {
            typeof(ExpressionEvaluator), typeof(ConditionEvaluator), typeof(WorkflowRun), typeof(WorkflowOutcome), typeof(WorkflowEngine),
            typeof(WorkflowPipelineHook), typeof(OnDemand.ExecuteWorkflowMessage), typeof(WorkflowJobState), typeof(WorkflowJobs),
            typeof(ICustomActivityHost), typeof(CustomActivityResult), typeof(Xrmd.Pipeline.Workflows.IWorkflowPipelineHook),
            typeof(Xrmd.Pipeline.Async.WorkflowJobRequest),
        };
        var found = types.SelectMany(SdkTypesNamedBy).ToList();
        found.AddRange(typeof(WorkflowOutcome).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(WorkflowOutcome))).SelectMany(SdkTypesNamedBy));
        foreach (var file in new[]
                 {
                     "Xrmd.Workflows/Engine/ExpressionEvaluator.cs", "Xrmd.Workflows/Engine/ConditionEvaluator.cs",
                     "Xrmd.Workflows/Engine/WorkflowRun.cs", "Xrmd.Workflows/Engine/WorkflowEngine.cs", "Xrmd.Workflows/Engine/RecordSteps.cs",
                     "Xrmd.Workflows/Engine/EmailStep.cs", "Xrmd.Workflows/Engine/ICustomActivityHost.cs",
                     "Xrmd.Workflows/Triggers/WorkflowPipelineHook.cs", "Xrmd.Workflows/OnDemand/ExecuteWorkflowMessage.cs",
                     "Xrmd.Workflows/Background/WorkflowJobState.cs", "Xrmd.Workflows/Background/WorkflowJobs.cs",
                     "Xrmd.Pipeline/Workflows/IWorkflowPipelineHook.cs", "Xrmd.Pipeline/Async/AsyncOperationQueue.cs",
                 })
        {
            var code = WithoutComments(File.ReadAllText(Path.Combine(RepositoryRoot(), "src", file)));
            if (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code))
                found.Add($"{file}: uses an SDK namespace");
        }
        found.Should().BeEmpty();
    }

    /// <summary>
    /// The background job handler and the waits on the model (S.2h1d, Decision 10): the members of these types and of their nested
    /// types, compiler-generated ones and constructor parameters included, name no type of an SDK namespace, generic arguments
    /// included; and their source files use no SDK namespace outside comments and string literals (the rules of
    /// <see cref="Engine_and_hooks_name_no_sdk_type"/>).
    /// </summary>
    [Fact]
    public void Jobs_and_waits_name_no_sdk_type()
    {
        var found = new[] { typeof(WorkflowJobHandler), typeof(WorkflowWaits) }.SelectMany(SdkTypesNamedBy).ToList();
        foreach (var file in new[] { "Xrmd.Workflows/Background/WorkflowJobHandler.cs", "Xrmd.Workflows/Background/WorkflowWaits.cs" })
        {
            var code = WithoutComments(File.ReadAllText(Path.Combine(RepositoryRoot(), "src", file)));
            if (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code))
                found.Add($"{file}: uses an SDK namespace");
        }
        found.Should().BeEmpty();
    }

    // ==== the expression corpus ======================================================================================================

    private static ValueExpr Var(string name) => new VariableRef(name);

    private static ValueExpr Col(string attribute, string? targetType = null) => new AttributeOf(Primary, attribute) { TargetType = targetType };

    private static IEnumerable<(string, ValueExpr)> Expressions()
    {
        // Literals: each type the step model gives, a null one and unknown ones.
        yield return ("literal String", new Literal("String", "x"));
        yield return ("literal Integer", new Literal("Integer", 3));
        yield return ("literal Decimal", new Literal("Decimal", 2.5m));
        yield return ("literal Double", new Literal("Double", 1.5d));
        yield return ("literal Boolean", new Literal("Boolean", true));
        yield return ("literal DateTime", new Literal("DateTime", Due));
        yield return ("literal Guid", new Literal("Guid", AccountId));
        yield return ("literal Money", new Literal("Money", 2.5m));
        yield return ("literal OptionSetValue", new Literal("OptionSetValue", 3));
        yield return ("literal EntityReference", new Literal("EntityReference", new EntityRefValue("systemuser", OtherId)));
        yield return ("literal of a null value", new Literal("Money", null));
        yield return ("literal of an unknown type", new Literal("Picklist", 1));
        yield return ("literal Money of an Int32 value", new Literal("Money", 3));

        // Columns, with and without a TargetType.
        yield return ("column text", Col("name"));
        yield return ("column Int32", Col("count"));
        yield return ("column Int64", Col("big"));
        yield return ("column money", Col("revenue"));
        yield return ("column option", Col("status"));
        yield return ("column reference with a name", Col("parentaccountid"));
        yield return ("column reference without a name", Col("primarycontactid"));
        yield return ("column date", Col("due"));
        yield return ("column empty", Col("empty"));
        yield return ("column missing", Col("nosuchcolumn"));
        yield return ("related column", new AttributeOf(new RecordRef.Related("parentaccountid"), "name"));
        yield return ("related column money", new AttributeOf(new RecordRef.Related("parentaccountid"), "revenue") { TargetType = MoneyType });
        yield return ("column money as TargetType Money (match)", Col("revenue", MoneyType));
        yield return ("column option as TargetType OptionSetValue (match)", Col("status", OptionType));
        yield return ("column reference as TargetType EntityReference (match)", Col("parentaccountid", Ref));
        yield return ("column Int32 as TargetType System.Int32 (match)", Col("count", "System.Int32"));
        yield return ("column text as TargetType System.Int32 (mismatch)", Col("name", "System.Int32"));
        yield return ("column money as TargetType System.Decimal (mismatch)", Col("revenue", "System.Decimal"));
        yield return ("column option as TargetType System.Int32 (mismatch)", Col("status", "System.Int32"));
        yield return ("column reference as TargetType System.Guid (mismatch)", Col("parentaccountid", "System.Guid"));
        yield return ("column empty as TargetType System.Int32", Col("empty", "System.Int32"));
        yield return ("column multi-select as TargetType System.Int32", Col("tags", "System.Int32"));

        // Conversions.
        yield return ("convert Guid to EntityReference", new Conversion("System.Guid", Ref, Col("key"), "contact"));
        yield return ("convert Guid to EntityReference of a text", new Conversion("System.Guid", Ref, Col("name"), "contact"));
        yield return ("convert Guid to EntityReference of an empty value", new Conversion("System.Guid", Ref, Col("empty"), "contact"));
        yield return ("convert Guid to EntityReference without a table", new Conversion("System.Guid", Ref, Col("key")));
        yield return ("convert EntityReference to EntityCollection (a party list)", new Conversion(Ref, Coll, Col("parentaccountid")));
        yield return ("convert EntityReference without a name to EntityCollection", new Conversion(Ref, Coll, Col("primarycontactid")));
        yield return ("convert EntityReference to EntityCollection of a text", new Conversion(Ref, Coll, Col("name")));
        yield return ("convert an unsupported pair", new Conversion("System.String", "System.Int32", Col("name")));

        // Arithmetic on each numeric kind, money and a date.
        var operands = new (string Name, ValueExpr Value)[]
        {
            ("Int32", Col("count")), ("Int64", Col("big")), ("Decimal", Col("amount")), ("Double", Col("ratio")), ("money", Col("revenue")),
            ("date", Col("due")),
        };
        foreach (var op in new[] { "Add", "Subtract", "Multiply", "Increment", "Decrement" })
            foreach (var (name, value) in operands)
                yield return ($"{op} on {name} and Int32 2", new Arithmetic(op, [value, new Literal("Integer", 2)]));
        foreach (var (name, value) in operands)
            yield return ($"Set on {name}", new Arithmetic("Set", [value]));
        yield return ("Add on Int32 and Decimal 0.5 (not whole)", new Arithmetic("Add", [Col("count"), new Literal("Decimal", 0.5m)]));
        yield return ("Add on Int64 and Decimal 0.5 (not whole)", new Arithmetic("Add", [Col("big"), new Literal("Decimal", 0.5m)]));
        yield return ("Add on Int32 and money", new Arithmetic("Add", [Col("count"), Col("revenue")]));
        yield return ("Add on money and Double", new Arithmetic("Add", [Col("revenue"), Col("ratio")]));
        yield return ("Add on Double and money", new Arithmetic("Add", [Col("ratio"), Col("revenue")]));
        yield return ("Add on date and Decimal 1.5", new Arithmetic("Add", [Col("due"), new Literal("Decimal", 1.5m)]));
        yield return ("Add on a local date", new Arithmetic("Add", [Var("duelocal"), new Literal("Integer", 1)]));
        yield return ("Add with a null operand", new Arithmetic("Add", [Col("count"), Col("empty")]));
        yield return ("Add with a null first operand", new Arithmetic("Add", [Col("empty"), Col("count")]));
        yield return ("Add overflowing Int32", new Arithmetic("Add", [Col("maxint"), new Literal("Integer", 1)]));
        yield return ("Add overflowing Decimal", new Arithmetic("Add", [Col("maxdecimal"), Col("maxdecimal")]));
        yield return ("Multiply overflowing Double", new Arithmetic("Multiply", [Col("maxdouble"), new Literal("Integer", 10)]));
        yield return ("Add overflowing a date", new Arithmetic("Add", [Col("maxdate"), new Literal("Integer", 1)]));
        yield return ("Add overflowing money", new Arithmetic("Add", [Col("maxmoney"), Col("maxdecimal")]));
        yield return ("Add with a text operand", new Arithmetic("Add", [Col("count"), Col("name")]));
        yield return ("Add on a text", new Arithmetic("Add", [Col("name"), Col("count")]));
        yield return ("Add with an option operand", new Arithmetic("Add", [Col("count"), Col("status")]));
        yield return ("Multiply a date", new Arithmetic("Multiply", [Col("due"), new Literal("Integer", 2)]));
        yield return ("Set with two operands", new Arithmetic("Set", [Col("count"), Col("big")]));
        yield return ("an unknown operator", new Arithmetic("Divide", [Col("count"), Col("big")]));
        yield return ("Add without operands", new Arithmetic("Add", []));
        yield return ("Increment with one operand", new Arithmetic("Increment", [Col("count")]));

        // Text.
        yield return ("concat of texts", new Concat([new Literal("String", "Follow up "), Col("name")]));
        yield return ("concat of a named reference", new Concat([new Literal("String", "Parent: "), Col("parentaccountid")]));
        yield return ("concat of an unnamed reference", new Concat([new Literal("String", "Contact: "), Col("primarycontactid")]));
        yield return ("concat of an option", new Concat([new Literal("String", "Status: "), Col("status")]));
        yield return ("concat of money", new Concat([Col("revenue")]));
        yield return ("concat of a multi-select", new Concat([new Literal("String", "Tags: "), Col("tags")]));
        yield return ("concat of only nulls", new Concat([Col("empty"), new Literal("String", null)]));
        yield return ("concat of a null and a text", new Concat([Col("empty"), Col("name")]));

        // The other kinds.
        yield return ("first non-null", new FirstNonNull([Col("empty"), Col("revenue"), Col("name")]));
        yield return ("first non-null of only nulls", new FirstNonNull([Col("empty"), Col("nosuchcolumn")]));
        yield return ("execution time", new ExecutionTime());
        foreach (var name in Variables().Keys) yield return ($"variable {name}", Var(name));
        yield return ("variable missing", Var("nosuchvariable"));
        yield return ("action output read before the step ran", new ActionOutput("ActionStep1_localParameter", "Total"));
        yield return ("action output read after the step ran", new ActionOutput("outputs", "Total"));
        yield return ("action output of a reference after the step ran", new ActionOutput("outputs", "Account"));
        yield return ("action output the step did not give", new ActionOutput("outputs", "Missing"));
        yield return ("action output of a variable that is not a step's outputs", new ActionOutput("text", "Total"));
        yield return ("a function call", new FunctionCall("Today", []));

        // DirectCast to each known type: of a null, a value of the same type and a value of another type.
        var casts = new (string Type, ValueExpr Same)[]
        {
            ("System.Decimal", Col("amount")), ("System.Int32", Col("count")), ("System.Double", Col("ratio")), ("System.Boolean", Col("flag")),
            ("System.DateTime", Col("due")), ("System.Guid", Col("key")), ("System.String", Col("name")), (Ref, Col("parentaccountid")),
            (Coll, new Conversion(Ref, Coll, Col("parentaccountid"))), (MoneyType, Col("revenue")), (OptionType, Col("status")),
            ("System.Int64", Col("big")),
        };
        foreach (var (type, same) in casts)
        {
            yield return ($"cast a null to {type}", new Cast(type, Col("empty")));
            yield return ($"cast a value of the same type to {type}", new Cast(type, same));
            yield return ($"cast a value of another type to {type}", new Cast(type, type == "System.String" ? Col("count") : Col("name")));
        }
    }

    // ==== the condition corpus =======================================================================================================

    private static IEnumerable<(string, ConditionExpr)> Conditions()
    {
        var pairs = new (string Name, string Left, string? Right)[]
        {
            ("Int32 3 and Decimal 3", "int3", "dec3"),
            ("Double 1.5 and Int64 2", "dbl15", "long2"),
            ("money 10.25 and Decimal 10.25", "money10", "dec10"),
            ("option 3 and Int32 3", "option3", "int3"),
            ("UTC date and a later UTC date", "dueutc", "later"),
            ("unspecified date and the same UTC date", "dueunspecified", "dueutc"),
            ("local date and the same UTC instant", "duelocal", "dueutc"),
            ("text and the same text in upper case", "text", "upper"),
            ("text and a part of it in upper case", "text", "part"),
            ("empty text and null", "emptytext", "null"),
            ("true and false", "yes", "no"),
            ("reference and a reference of another table with the same id", "ref1", "ref1other"),
            ("reference and another reference", "ref1", "ref2"),
            ("reference and its Guid", "ref1", "guid1"),
            ("null and Int32 3", "null", "int3"),
            ("Int32 3 and null", "int3", "null"),
            ("text and Int32 3", "text", "int3"),
            ("UTC date and Int32 3", "dueutc", "int3"),
            ("a record and a text", "record", "text"),
        };
        var operators = new[]
        {
            "Equal", "NotEqual", "GreaterThan", "GreaterEqual", "LessThan", "LessEqual", "Contains", "DoesNotContain", "BeginsWith", "EndsWith",
            "Between",
        };
        foreach (var (name, left, right) in pairs)
        {
            foreach (var op in operators)
                yield return ($"{op} on {name}", new ConditionExpr.Compare(op, Var(left), right is null ? null : Var(right)));
            yield return ($"Null on the left of {name}", new ConditionExpr.Compare("Null", Var(left), null));
            yield return ($"NotNull on the left of {name}", new ConditionExpr.Compare("NotNull", Var(left), null));
        }
        yield return ("Equal without a value to compare with", new ConditionExpr.Compare("Equal", Var("int3"), null));
        yield return ("Equal on a column read", new ConditionExpr.Compare("Equal", Col("status"), new Literal("OptionSetValue", 3)));
        yield return ("Equal on a multi-select", new ConditionExpr.Compare("Equal", Col("tags"), new Literal("OptionSetValue", 1)));
        yield return ("Equal on a reference column and a literal reference",
            new ConditionExpr.Compare("Equal", Col("parentaccountid"), new Literal("EntityReference", new EntityRefValue("account", ParentId))));
        var holds = new ConditionExpr.Compare("Equal", Var("int3"), Var("dec3"));
        var fails = new ConditionExpr.Compare("Equal", Var("int3"), Var("long2"));
        var faults = new ConditionExpr.Compare("Between", Var("int3"), Var("long2"));
        yield return ("And of a true and a false", new ConditionExpr.And(holds, fails));
        yield return ("And of a false and a fault (not evaluated)", new ConditionExpr.And(fails, faults));
        yield return ("Or of a false and a true", new ConditionExpr.Or(fails, holds));
        yield return ("Or of a true and a fault (not evaluated)", new ConditionExpr.Or(holds, faults));
        yield return ("Not of a true", new ConditionExpr.Not(holds));
        yield return ("Not of a fault", new ConditionExpr.Not(faults));
    }

    // ==== the job state corpus =======================================================================================================

    /// <summary>A new job's state on <c>account</c> <see cref="AccountId"/>, through the <c>Start</c> the state has.</summary>
    private static WorkflowJobState Start()
    {
        var start = typeof(WorkflowJobState).GetMethod(nameof(WorkflowJobState.Start), BindingFlags.Public | BindingFlags.Static)!;
        return (WorkflowJobState)start.Invoke(null, [Activation, Reference(start.GetParameters()[1].ParameterType, "account", AccountId, "Contoso")])!;
    }

    /// <summary><see cref="V"/> for the job state: the values are model values once the state's primary is a model reference.</summary>
    private static readonly bool StateOnModel =
        typeof(WorkflowJobState).GetProperty(nameof(WorkflowJobState.Primary))!.PropertyType != typeof(EntityReference);

    private static object? StateValue(object? sdk) => StateOnModel ? SdkRecords.ValueToModel(sdk) : sdk;

    private static IEnumerable<(string, Func<string>)> JobStates()
    {
        var kept = new (string Name, object? Value)[]
        {
            ("null", null), ("text", "Ünïcode \"quoted\" text"), ("empty text", ""), ("Boolean", true), ("Int32", int.MinValue),
            ("Int64", long.MaxValue), ("Decimal", 12345.678901234567890123456789m), ("Double", 0.1d + 0.2d), ("Guid", AccountId),
            ("UTC date", Due), ("unspecified date", DateTime.SpecifyKind(Due, DateTimeKind.Unspecified)), ("local date", Due.ToLocalTime()),
            ("option", new OptionSetValue(128830001)), ("money", new Money(-0.01m)),
            ("reference with a name", new EntityReference("contact", OtherId) { Name = "Ada Example" }),
        };
        yield return ("variables of every kept type", () => RoundTrip(kept));
        yield return ("no variable", () => RoundTrip([]));
        yield return ("a record (not kept)", () => RoundTrip([("record", new Entity("account", AccountId) { ["name"] = "Contoso" })]));
        yield return ("a collection (not kept)", () => RoundTrip([("party", new EntityCollection([new Entity("activityparty")]))]));
        yield return ("action outputs (not kept)", () => RoundTrip([("outputs", new Dictionary<string, object?> { ["Total"] = 3m })]));
        yield return ("malformed data", () => Parse("{not json"));
        yield return ("data without a workflow", () => Parse("{}"));
        yield return ("data without a record id", () => Parse($$"""{"ActivationId":"{{Activation}}","Entity":"account","Id":"{{Guid.Empty}}"}"""));
        yield return ("a variable with an unknown tag", () => Parse(
            "{\"ActivationId\":\"" + Activation + "\",\"Entity\":\"account\",\"Id\":\"" + AccountId + "\",\"ResumePath\":\"0/1\",\"Variables\":{\"x\":{\"Type\":\"Widget\",\"Value\":1}}}"));
        yield return ("a variable whose value does not read as its tag", () => Parse(
            "{\"ActivationId\":\"" + Activation + "\",\"Entity\":\"account\",\"Id\":\"" + AccountId + "\",\"ResumePath\":null,\"Variables\":{\"x\":{\"Type\":\"Int32\",\"Value\":\"three\"}}}"));
        yield return ("a reference variable without its id", () => Parse(
            "{\"ActivationId\":\"" + Activation + "\",\"Entity\":\"account\",\"Id\":\"" + AccountId + "\",\"ResumePath\":null,\"Variables\":{\"x\":{\"Type\":\"EntityReference\",\"Value\":{\"logicalName\":\"account\"}}}}"));
    }

    /// <summary>
    /// <see cref="WorkflowJobState.ToJson"/> of <paramref name="variables"/>, then <see cref="WorkflowJobState.Serialize"/>,
    /// <see cref="WorkflowJobState.Parse"/> and <see cref="WorkflowJobState.RestoreInto"/>: the stored text and what is read back, or
    /// the fault.
    /// </summary>
    private static string RoundTrip((string Name, object? Value)[] variables)
    {
        try
        {
            var state = Start() with
            {
                ResumePath = "0/2/1",
                Variables = WorkflowJobState.ToJson(variables.Select(v => KeyValuePair.Create(v.Name, StateValue(v.Value))), "Values twin"),
            };
            return "data: " + state.Serialize() + "\n" + Read(state.Serialize());
        }
        catch (Exception ex)
        {
            return "fault: " + Fault(ex) + "\n";
        }
    }

    private static string Parse(string data)
    {
        try
        {
            return "data: " + data + "\n" + Read(data);
        }
        catch (Exception ex)
        {
            return "fault: " + Fault(ex) + "\n";
        }
    }

    private static string Read(string data)
    {
        var parsed = WorkflowJobState.Parse(data);
        var text = new StringBuilder("parsed: activation ").Append(parsed.ActivationId.ToString("D")).Append(", primary ").Append(Value(parsed.Primary))
            .Append(", resume ").Append(parsed.ResumePath ?? "null").Append('\n');
        var restored = new Dictionary<string, object?>(StringComparer.Ordinal);
        try
        {
            parsed.RestoreInto(restored);
        }
        catch (Exception ex)
        {
            return text.Append("restore fault: ").Append(Fault(ex)).Append('\n').ToString();
        }
        foreach (var (name, value) in restored) text.Append("  ").Append(name).Append(": ").Append(Value(value)).Append('\n');
        return text.ToString();
    }

    // ==== text =======================================================================================================================

    /// <summary>
    /// A value by its kind, the same text for an SDK value and its model twin: <c>option 3</c>, <c>money 2.5</c>, <c>reference
    /// {table} {id} name {name}</c>, <c>record {table} {id} {columns}</c>, <c>collection {entity name} ... [{records}]</c>, an
    /// action's outputs as <c>outputs {name: value, ...}</c>, and a primitive with its CLR type (<c>Int32 3</c>, <c>String "x"</c>,
    /// <c>DateTime {kind} {time}</c>, a local date by its UTC instant), <c>null</c>.
    /// </summary>
    public static string Value(object? value) => value switch
    {
        null => "null",
        OptionSetValue o => "option " + o.Value.ToString(CultureInfo.InvariantCulture),
        ChoiceValue o => "option " + o.Value.ToString(CultureInfo.InvariantCulture),
        Money m => "money " + m.Value.ToString(CultureInfo.InvariantCulture),
        MoneyValue m => "money " + m.Value.ToString(CultureInfo.InvariantCulture),
        EntityReference r => ReferenceText(r.LogicalName, r.Id, r.Name, r.KeyAttributes.Count, r.RowVersion),
        RecordReference r => ReferenceText(r.LogicalName, r.Id, r.Name, r.KeyAttributes.Count, r.RowVersion),
        Entity e => RecordText(e.LogicalName, e.Id, e.Attributes.Select(a => (a.Key, (object?)a.Value)), e.KeyAttributes.Count, e.RelatedEntities.Count),
        Record e => RecordText(e.LogicalName, e.Id, e.Attributes.Select(a => (a.Key, a.Value)), e.KeyAttributes.Count, e.RelatedRecords.Count),
        EntityCollection c => CollectionText(c.EntityName, c.MoreRecords, c.PagingCookie, c.TotalRecordCount, c.TotalRecordCountLimitExceeded,
            c.Entities.Cast<object?>()),
        RecordCollection c => CollectionText(c.EntityName, c.MoreRecords, c.PagingCookie, c.TotalRecordCount, c.TotalRecordCountLimitExceeded,
            c.Records.Cast<object?>()),
        string s => "String \"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
        DateTime d => "DateTime " + d.Kind + " " + (d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : d).ToString("yyyy-MM-ddTHH:mm:ss.fffffff",
            CultureInfo.InvariantCulture) + (d.Kind == DateTimeKind.Local ? " (as UTC)" : ""),
        double x => "Double " + x.ToString("R", CultureInfo.InvariantCulture),
        IDictionary<string, object?> outputs => "outputs {" + string.Join(", ", outputs.Select(o => o.Key + ": " + Value(o.Value))) + "}",
        IFormattable f => value.GetType().Name + " " + f.ToString(null, CultureInfo.InvariantCulture),
        bool b => "Boolean " + (b ? "true" : "false"),
        IEnumerable e => value.GetType().Name + " [" + string.Join(", ", e.Cast<object?>().Select(Value)) + "]",
        _ => value.GetType().Name + " " + value,
    };

    private static string ReferenceText(string logicalName, Guid id, string? name, int keys, string? rowVersion) =>
        "reference " + logicalName + " " + id.ToString("D") + " name " + (name is null ? "null" : Value(name))
        + (keys == 0 ? "" : " keys " + keys.ToString(CultureInfo.InvariantCulture)) + (rowVersion is null ? "" : " row version " + rowVersion);

    private static string RecordText(string logicalName, Guid id, IEnumerable<(string Key, object? Value)> attributes, int keys, int related) =>
        "record " + logicalName + " " + id.ToString("D") + " {" + string.Join(", ", attributes.Select(a => a.Key + ": " + Value(a.Value))) + "}"
        + (keys == 0 ? "" : " keys " + keys.ToString(CultureInfo.InvariantCulture))
        + (related == 0 ? "" : " related " + related.ToString(CultureInfo.InvariantCulture));

    private static string CollectionText(string? entityName, bool more, string? cookie, int total, bool exceeded, IEnumerable<object?> records) =>
        "collection " + (entityName ?? "(no entity name)") + " more " + (more ? "true" : "false") + " cookie " + (cookie ?? "null") + " total "
        + total.ToString(CultureInfo.InvariantCulture) + " exceeded " + (exceeded ? "true" : "false") + " [" + string.Join(", ", records.Select(Value)) + "]";

    /// <summary>An exception: its type, and for a fault its code and status, then its message.</summary>
    public static string Fault(Exception ex)
    {
        if (ex is TargetInvocationException { InnerException: { } inner }) ex = inner;
        return ex switch
        {
            XrmdFaultException x => string.Create(CultureInfo.InvariantCulture, $"{x.GetType().Name}|0x{x.ErrorCode:X8}|{x.HttpStatus}|{OneLine(x.Message)}"),
            _ => ex.GetType().FullName + "|" + OneLine(ex.Message),
        };
    }

    private static string OneLine(string text) => text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>
    /// Compares <paramref name="text"/> with <c>tests/fixtures/workflow-engine-twin/{name}</c>: a missing file is written once and the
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
}
