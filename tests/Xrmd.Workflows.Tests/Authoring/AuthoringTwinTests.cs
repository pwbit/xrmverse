using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.TestSupport;
using Xrmd.Workflows.Authoring;
using Xrmd.Workflows.Engine;
using Fake = Xrmd.Workflows.Tests.Authoring.FakeAuthoringEnvironment;

namespace Xrmd.Workflows.Tests.Authoring;

/// <summary>
/// The twin pins of workflow authoring (S.2h1b, Decision 7): what <see cref="PropertyTypes"/>, the core message arguments of the
/// authoring environment and <see cref="WorkflowCompiler"/> answer today, written once to <c>tests/fixtures/workflow-authoring-twin/</c>
/// and compared on every later run. The columns are built as SDK metadata with the builders of <see cref="FakeAuthoringEnvironment"/>
/// and converted once with <see cref="SdkMetadataBridge.ToModel(EntityMetadata)"/>; each member is reached by reflection, on the model
/// type when it takes one, else on the SDK type (S.2h1b, Decision 7). So the tests compile and read the same whichever types authoring
/// takes. They are twin pins of authoring, not goldens of a stored or wire format.
/// </summary>
public sealed class AuthoringTwinTests
{
    private const string TwinDirectory = "workflow-authoring-twin";
    private const string Types = "xrmv_types";

    private static readonly Guid Missing = new("5e1f0000-0000-4000-8000-0000000000ff");

    // ---- the three pins ------------------------------------------------------------------------------------------------

    [Fact]
    public void Property_types_are_todays()
    {
        var sdk = TypesTable();
        var model = SdkMetadataBridge.ToModel(TypesTable());
        var text = new StringBuilder();
        foreach (var column in sdk.Attributes)
        {
            var twin = model.Attributes!.Single(c => c.LogicalName == column.LogicalName);
            var type = Dispatch(nameof(PropertyTypes.Of), twin, column);
            if (type is not null) type.Should().BeOfType<PropertyType>();
            var options = Dispatch(nameof(PropertyTypes.Options), twin, column);
            options.Should().BeAssignableTo<IReadOnlyList<int>>();
            text.Append(column.LogicalName).Append(": ").Append(((PropertyType?)type)?.Name ?? "null")
                .Append(" [").Append(string.Join(", ", (IReadOnlyList<int>)options!)).Append("]\n");
        }
        AssertTwin("property-types.txt", text.ToString());
    }

    [Fact]
    public void Core_message_arguments_are_todays()
    {
        var text = new StringBuilder();
        foreach (var name in CoreMessageCorpus)
        {
            var arguments = CoreMessageArguments(name);
            text.Append(name).Append(':');
            if (arguments.Count > 0)
                text.Append(' ').Append(string.Join("; ", arguments.Select(a => $"{(a.IsInput ? "in" : "out")} {a.Name}:{a.ClrType}")));
            text.Append('\n');
        }
        AssertTwin("core-message-arguments.txt", text.ToString());
    }

    [Fact]
    public async Task Compiles_are_todays()
    {
        var text = new StringBuilder();
        foreach (var (name, yaml, configure) in CompileCorpus())
        {
            var env = new FakeAuthoringEnvironment(extraTables: [TypesTable()]);
            configure?.Invoke(env);
            text.Append("=== ").Append(name).Append(" ===\n");
            try
            {
                var result = await WorkflowCompiler.CompileAsync(yaml, env, null, default);
                text.Append("xaml:\n").Append(GoldenXaml.Canonical(result.Xaml));
                if (text[^1] != '\n') text.Append('\n');
                text.Append("row:\n");
                foreach (var property in typeof(WorkflowRow).GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    var value = property.GetValue(result.Row);
                    text.Append("  ").Append(property.Name).Append(": ")
                        .Append(value is string s && s == result.Xaml ? "String:<the xaml above>" : Value(value)).Append('\n');
                }
            }
            catch (WorkflowCompileException ex)
            {
                text.Append("errors:\n");
                foreach (var error in ex.Errors)
                    text.Append("  ").Append(error.At is { } at ? $"{at.Line}:{at.Column}" : "-:-").Append(": ").Append(OneLine(error.Message)).Append('\n');
            }
        }
        AssertTwin("compiles.txt", text.ToString());
    }

    // ---- the metadata reads on the model --------------------------------------------------------------------------------

    /// <summary>
    /// The metadata reads of authoring on the model (S.2h1b, Decision 2): the parameters, return types, fields and properties of
    /// <see cref="PropertyTypes"/>, <see cref="IAuthoringEnvironment"/> and the compiler's private <c>Binder</c> and of their nested
    /// types, compiler-generated ones included, name no type of an SDK namespace, generic arguments included; and their source files
    /// use no SDK namespace outside comments and string literals (the rule of <c>SdkUsageTests</c>).
    /// </summary>
    [Fact]
    public void Metadata_reads_name_no_sdk_type()
    {
        var binder = typeof(WorkflowCompiler).GetNestedType("Binder", BindingFlags.NonPublic);
        binder.Should().NotBeNull("the compiler binds a document with its private Binder");
        var found = new List<string>();
        foreach (var type in new[] { typeof(PropertyTypes), typeof(IAuthoringEnvironment), binder! })
            found.AddRange(SdkTypesNamedBy(type));
        foreach (var file in new[] { "PropertyTypes.cs", "IAuthoringEnvironment.cs", "WorkflowCompiler.Binder.cs" })
        {
            var code = WithoutComments(File.ReadAllText(Path.Combine(RepoRoot(), "src", "Xrmd.Workflows", "Authoring", file)));
            if (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code))
                found.Add($"{file}: uses an SDK namespace");
        }
        found.Should().BeEmpty();
    }

    /// <summary>
    /// The authoring environment off the SDK (S.2h1b, Decisions 3 and 4): the parameters, return types, fields and properties of
    /// <see cref="AuthoringEnvironment"/> and <see cref="CoreMessageArguments"/> and of their nested types, compiler-generated ones
    /// included, name no type of an SDK namespace, generic arguments included; and their source files use no SDK namespace outside
    /// comments and string literals (the rule of <c>SdkUsageTests</c>).
    /// </summary>
    [Fact]
    public void Environment_names_no_sdk_type()
    {
        var found = new List<string>();
        foreach (var type in new[] { typeof(AuthoringEnvironment), typeof(CoreMessageArguments) })
            found.AddRange(SdkTypesNamedBy(type));
        foreach (var file in new[] { "AuthoringEnvironment.cs", "CoreMessageArguments.cs" })
        {
            var code = WithoutComments(File.ReadAllText(Path.Combine(RepoRoot(), "src", "Xrmd.Workflows", "Authoring", file)));
            if (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code))
                found.Add($"{file}: uses an SDK namespace");
        }
        found.Should().BeEmpty();
    }

    /// <summary>
    /// The authoring service through the pipeline's model entry (S.2h1b, Decision 5): the parameters, return types, fields and
    /// properties of <see cref="WorkflowAuthoring"/> and of its nested types, compiler-generated ones included, name no type of an SDK
    /// namespace, generic arguments included; and its source file uses no SDK namespace outside comments and string literals (the rule
    /// of <c>SdkUsageTests</c>).
    /// </summary>
    [Fact]
    public void Authoring_names_no_sdk_type()
    {
        var found = SdkTypesNamedBy(typeof(WorkflowAuthoring));
        var code = WithoutComments(File.ReadAllText(Path.Combine(RepoRoot(), "src", "Xrmd.Workflows", "Authoring", "WorkflowAuthoring.cs")));
        if (SdkUsing.IsMatch(code) || SdkQualifiedName.IsMatch(code))
            found.Add("WorkflowAuthoring.cs: uses an SDK namespace");
        found.Should().BeEmpty();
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

    // ---- dispatch ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>PropertyTypes.{name}</c>: the public member whose parameter takes a <see cref="ColumnDefinition"/> when there is one, with
    /// <paramref name="model"/>; else the SDK member, with <paramref name="sdk"/> (S.2h1b, Decision 7).
    /// </summary>
    private static object? Dispatch(string name, ColumnDefinition model, AttributeMetadata sdk)
    {
        var members = typeof(PropertyTypes).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == name && m.GetParameters().Length == 1).ToList();
        var onModel = members.SingleOrDefault(m => m.GetParameters()[0].ParameterType.IsAssignableFrom(typeof(ColumnDefinition)));
        return onModel is not null
            ? onModel.Invoke(null, [model])
            : members.Single(m => m.GetParameters()[0].ParameterType == typeof(AttributeMetadata)).Invoke(null, [sdk]);
    }

    /// <summary>
    /// The arguments of a core message: <c>CoreMessageArguments.Of(string)</c> of <c>Xrmd.Workflows.Authoring</c> when that type exists,
    /// else the environment's own <c>CoreMessageArguments(string)</c> (S.2h1b, Decision 7).
    /// </summary>
    internal static IReadOnlyList<CalleeArgument> CoreMessageArguments(string message)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var member = typeof(PropertyTypes).Assembly.GetType("Xrmd.Workflows.Authoring.CoreMessageArguments")?.GetMethod("Of", flags, [typeof(string)])
                     ?? typeof(AuthoringEnvironment).GetMethod("CoreMessageArguments", flags, [typeof(string)]);
        member.Should().NotBeNull("the core message arguments are read by one of the two members");
        return (IReadOnlyList<CalleeArgument>)member!.Invoke(null, [message])!;
    }

    // ---- the type corpus -----------------------------------------------------------------------------------------------

    /// <summary>
    /// The table of the type corpus: one column of every SDK metadata class, a choice without option set, one without options, one
    /// with an option without value, and a status column with an option without state.
    /// </summary>
    internal static EntityMetadata TypesTable()
    {
        var status = new StatusAttributeMetadata { LogicalName = "statuscode" };
        status.OptionSet = new OptionSetMetadata(new OptionMetadataCollection(
        [
            new StatusOptionMetadata { Value = 1, Label = new Label("Active", 1033), State = 0 },
            new StatusOptionMetadata { Value = 2, Label = new Label("Inactive", 1033), State = 1 },
            new StatusOptionMetadata { Value = 3, Label = new Label("Stateless", 1033), State = null },
        ]));
        var multi = new MultiSelectPicklistAttributeMetadata
        {
            LogicalName = "xrmv_multiselect",
            OptionSet = new OptionSetMetadata(new OptionMetadataCollection([new OptionMetadata(new Label("One", 1033), 1), new OptionMetadata(new Label("Two", 1033), 2)])),
        };
        var valueless = new PicklistAttributeMetadata
        {
            LogicalName = "xrmv_valueless",
            OptionSet = new OptionSetMetadata(new OptionMetadataCollection([new OptionMetadata(new Label("None", 1033), null), new OptionMetadata(new Label("Three", 1033), 3)])),
        };
        var noOptions = new PicklistAttributeMetadata { LogicalName = "xrmv_nooptions", OptionSet = new OptionSetMetadata(new OptionMetadataCollection([])) };
        return Fake.Entity(Types, "xrmv_typesid", "xrmv_string",
            Fake.Str("xrmv_string"),
            new MemoAttributeMetadata { LogicalName = "xrmv_memo" },
            new IntegerAttributeMetadata { LogicalName = "xrmv_integer" },
            new BigIntAttributeMetadata { LogicalName = "xrmv_bigint" },
            new DecimalAttributeMetadata { LogicalName = "xrmv_decimal" },
            new DoubleAttributeMetadata { LogicalName = "xrmv_double" },
            new MoneyAttributeMetadata { LogicalName = "xrmv_money" },
            new BooleanAttributeMetadata { LogicalName = "xrmv_boolean" },
            new DateTimeAttributeMetadata { LogicalName = "xrmv_datetime" },
            Fake.Choice("xrmv_picklist", (1, "One"), (2, "Two")),
            multi,
            Fake.State(),
            status,
            new EntityNameAttributeMetadata { LogicalName = "xrmv_entityname" },
            Fake.Lookup("xrmv_lookup", "account"),
            Fake.Lookup("xrmv_regarding", "account", "contact", "xrmv_order"),
            Fake.Typed(new LookupAttributeMetadata { LogicalName = "xrmv_customerid", Targets = ["account", "contact"] }, AttributeTypeCode.Customer),
            Fake.Owner(),
            Fake.Party("xrmv_party"),
            new UniqueIdentifierAttributeMetadata { LogicalName = "xrmv_guid" },
            new ImageAttributeMetadata { LogicalName = "xrmv_image" },
            new FileAttributeMetadata { LogicalName = "xrmv_file" },
            new AttributeMetadata { LogicalName = "xrmv_plain" },
            new PicklistAttributeMetadata { LogicalName = "xrmv_nooptionset" },
            noOptions,
            valueless,
            Fake.CreatedOn());
    }

    // ---- the core message corpus ---------------------------------------------------------------------------------------

    /// <summary>
    /// The names of the core's messages and of its messages answered outside the pipeline as they are today, copied as literals, then
    /// SetState in three cases and a name of no message (S.2h1b, Decision 7).
    /// </summary>
    private static readonly string[] CoreMessageCorpus =
    [
        "Create", "Retrieve", "Update", "Delete", "RetrieveMultiple", "Assign", "Associate", "Disassociate", "GrantAccess", "ModifyAccess",
        "RevokeAccess", "AddPrivilegesRole", "ReplacePrivilegesRole", "RemovePrivilegeRole", "InitializeFileBlocksUpload", "UploadBlock",
        "CommitFileBlocksUpload", "DeleteFile", "InitializeFileBlocksDownload", "DownloadBlock", "AddUserToRecordTeam",
        "RemoveUserFromRecordTeam", "RetrieveEntityChanges", "PublishDuplicateRule", "UnpublishDuplicateRule", "RetrieveDuplicates",
        "BulkDetectDuplicates", "RetrieveExchangeRate", "SendEmail", "GetTrackingTokenEmail", "Upsert", "ExecuteCosmosSqlQuery", "AddToQueue",
        "RemoveFromQueue", "RouteTo", "AddPrincipalToQueue", "PickFromQueue", "ReleaseToQueue", "RetrieveUserQueues", "CalculateRollupField",
        "ExecuteWorkflow",
        "WhoAmI", "RetrieveUserPrivileges", "RetrieveAppComponents", "RetrieveUnpublished", "InitializeFrom", "RetrieveEntity",
        "RetrieveAttribute", "ImportSolution", "RetrieveFormattedImportJobResults", "RetrievePrincipalAccess",
        "RetrieveSharedPrincipalsAndAccess", "ImportSolutionAsync", "ExecuteAsync", "UninstallSolutionAsync", "StageAndUpgradeAsync",
        "DeleteAndPromoteAsync", "ExportSolution", "StageAndUpgrade", "DeleteAndPromote", "CreateEntity", "CreateAttribute", "CreateOneToMany",
        "CreateManyToMany", "CreateCustomerRelationships", "CreateOptionSet", "UpdateEntity", "UpdateAttribute", "UpdateOptionSet",
        "InsertOptionValue", "UpdateOptionValue", "DeleteEntity", "DeleteAttribute", "DeleteRelationship", "DeleteOptionSet", "PublishXml",
        "PublishAllXml", "AddSolutionComponent", "RemoveSolutionComponent", "RetrieveRelationship", "RetrieveOptionSet", "RetrieveAllOptionSets",
        "RetrieveAllEntities", "RetrieveAuditDetails", "RetrieveRecordChangeHistory", "RetrieveAttributeChangeHistory",
        "DeleteRecordChangeHistory", "DeleteAuditData",
        "SetState", "setstate", "ASSIGN", "Nope",
    ];

    // ---- the compile corpus --------------------------------------------------------------------------------------------

    private static string OnTypes(string steps, string entity = Types) =>
        $"kind: workflow\nname: Twin\nentity: {entity}\nmode: background\ntrigger:\n  create: true\nsteps:\n{steps}\n";

    private static string Set(string column, string value) => OnTypes($"  - update: {{ record: primary, set: {{ {column}: {value} }} }}");

    private static string Fixture(string file) =>
        File.ReadAllText(Path.Combine(RepoRoot(), "tests", "fixtures", "workflows", "yaml", file));

    /// <summary>Adds a message of the fake's <see cref="FakeAuthoringEnvironment.Messages"/> with today's core arguments of <paramref name="core"/>.</summary>
    private static Action<FakeAuthoringEnvironment> Message(string name, string core) => env => env.Messages[name] = [.. CoreMessageArguments(core)];

    private static Action<FakeAuthoringEnvironment> Activity(bool sdk) => env =>
    {
        env.WorkflowSdkAvailable = sdk;
        env.WorkflowActivities.Add(("Example.Activities.Normalize", "Example.Activities"));
    };

    private const string Normalize =
        "  - customActivity: { type: Example.Activities.Normalize, assembly: Example.Activities, inputs: { Input: { field: xrmv_string }, Times: 2 }, outputs: { Normalized: result } }";

    private static IEnumerable<(string Name, string Yaml, Action<FakeAuthoringEnvironment>? Configure)> CompileCorpus()
    {
        foreach (var file in new[] { "oncreate.yaml", "onupdate.yaml", "child.yaml", "business-rule.yaml", "recalculate.yaml" })
            yield return ($"fixture {file}", Fixture(file), null);

        yield return ("unknown table", OnTypes("  - stop: { status: succeeded }", entity: "xrmv_nothing"), null);
        yield return ("unknown column", Set("xrmv_nothing", "x"), null);
        foreach (var column in new[] { "xrmv_bigint", "xrmv_multiselect", "xrmv_entityname", "xrmv_image", "xrmv_file", "xrmv_plain" })
            yield return ($"set of {column}, a type a workflow cannot read or set", Set(column, "1"), null);
        yield return ("read of xrmv_bigint, a type a workflow cannot read or set", Set("xrmv_string", "{ field: xrmv_bigint }"), null);
        yield return ("set of every column a workflow sets", OnTypes(
            "  - update:\n      record: primary\n      set:\n        xrmv_string: text\n        xrmv_memo: memo\n        xrmv_integer: 7\n" +
            "        xrmv_decimal: 1.5\n        xrmv_double: 2.5\n        xrmv_money: 3.25\n        xrmv_boolean: true\n" +
            "        xrmv_datetime: 2026-01-02T03:04:05Z\n        xrmv_picklist: 2\n        xrmv_guid: 5e1f0000-0000-4000-8000-000000000003\n" +
            "        xrmv_lookup: { lookup: account, id: 5e1f0000-0000-4000-8000-000000000002 }\n        xrmv_party: { field: xrmv_party }\n" +
            "        xrmv_customerid: { field: xrmv_customerid }\n        xrmv_regarding: { field: xrmv_lookup }"), null);

        yield return ("related record through a lookup to one table", OnTypes("  - update: { record: { related: xrmv_lookup }, set: { name: Parent } }"), null);
        yield return ("related record through a lookup to three tables", OnTypes("  - update: { record: { related: xrmv_regarding }, set: { name: Parent } }"), null);
        yield return ("related record through a customer lookup", OnTypes("  - update: { record: { related: xrmv_customerid }, set: { name: Parent } }"), null);
        yield return ("related record through the owner", OnTypes("  - update: { record: { related: ownerid }, set: { fullname: Owner } }"), null);
        yield return ("field of a related record through a lookup to one table", Set("xrmv_string", "{ field: name, related: xrmv_lookup }"), null);
        yield return ("field of a related record through a lookup to three tables", Set("xrmv_string", "{ field: name, related: xrmv_regarding }"), null);

        yield return ("option value in the choice", Set("xrmv_picklist", "2"), null);
        yield return ("option value not in the choice", Set("xrmv_picklist", "9"), null);
        yield return ("option value of a choice without option set", Set("xrmv_nooptionset", "1"), null);
        yield return ("option value of a choice without options", Set("xrmv_nooptions", "1"), null);
        yield return ("option value of a choice with an option without value", Set("xrmv_valueless", "3"), null);
        yield return ("option value not in a choice with an option without value", Set("xrmv_valueless", "4"), null);
        yield return ("option value of a status column with an option without state", Set("xrmv_string", "x").Replace("xrmv_string: x", "statuscode: 3", StringComparison.Ordinal), null);

        yield return ("state and status pair in the table", OnTypes("  - setState: { record: primary, state: 1, status: 2 }"), null);
        yield return ("state not in the table", OnTypes("  - setState: { record: primary, state: 5, status: 1 }"), null);
        yield return ("status not of the state", OnTypes("  - setState: { record: primary, state: 0, status: 2 }"), null);
        yield return ("status whose option has no state", OnTypes("  - setState: { record: primary, state: 0, status: 3 }"), null);
        yield return ("state and status on a table without them", OnTypes("  - setState: { record: primary, state: 0, status: 1 }", entity: "transactioncurrency"), null);

        yield return ("assign on a table with an owner", OnTypes($"  - assign: {{ record: primary, owner: {{ lookup: systemuser, id: {Fake.Ada} }} }}"), null);
        yield return ("assign to a table not a target of the owner", OnTypes($"  - assign: {{ record: primary, owner: {{ lookup: account, id: {Fake.Contoso} }} }}"), null);
        yield return ("assign on a table without an owner", OnTypes($"  - assign: {{ record: primary, owner: {{ lookup: systemuser, id: {Fake.Ada} }} }}", entity: "transactioncurrency"), null);

        yield return ("set of a column not valid for create", OnTypes("  - create: { entity: xrmv_types, set: { createdon: 2026-01-02T03:04:05Z } }"), null);
        yield return ("set of a column not valid for update", Set("xrmv_typesid", "5e1f0000-0000-4000-8000-000000000003"), null);
        yield return ("set of a column valid for create only", OnTypes("  - create: { entity: xrmv_types, set: { xrmv_typesid: 5e1f0000-0000-4000-8000-000000000003 } }"), null);

        yield return ("lookup literal to a target that exists", Set("xrmv_lookup", $"{{ lookup: account, id: {Fake.Contoso} }}"), null);
        yield return ("lookup literal to a target that does not exist", Set("xrmv_lookup", $"{{ lookup: account, id: {Missing} }}"), null);
        yield return ("lookup literal to a table not a target, of a record that exists", Set("xrmv_lookup", $"{{ lookup: systemuser, id: {Fake.Ada} }}"), null);
        yield return ("lookup literal to a table not a target, of a record that does not exist", Set("xrmv_lookup", $"{{ lookup: contact, id: {Missing} }}"), null);
        yield return ("lookup literal to a table of three targets", Set("xrmv_regarding", $"{{ lookup: account, id: {Fake.Contoso} }}"), null);
        yield return ("lookup literal through a customer lookup", Set("xrmv_customerid", $"{{ lookup: account, id: {Fake.Contoso} }}"), null);
        yield return ("lookup literal to an unknown table", Set("xrmv_lookup", $"{{ lookup: xrmv_nothing, id: {Missing} }}"), null);
        yield return ("lookup literal into a text column", Set("xrmv_string", $"{{ lookup: account, id: {Fake.Contoso} }}"), null);

        yield return ("perform action of a custom API, known input", OnTypes("  - performAction: { message: xrmv_Score, inputs: { Factor: 2.5, Label: Hi, Count: 3 } }"), null);
        yield return ("perform action of a custom API, unknown input", OnTypes("  - performAction: { message: xrmv_Score, inputs: { Nope: 1 } }"), null);
        yield return ("perform action of Assign, known input", OnTypes($"  - performAction: {{ message: Assign, target: primary, inputs: {{ Assignee: {{ lookup: systemuser, id: {Fake.Ada} }} }} }}"), Message("Assign", "Assign"));
        yield return ("perform action of Assign, unknown input", OnTypes("  - performAction: { message: Assign, target: primary, inputs: { Nope: 1 } }"), Message("Assign", "Assign"));
        yield return ("perform action of assign, known input", OnTypes($"  - performAction: {{ message: assign, target: primary, inputs: {{ Assignee: {{ lookup: systemuser, id: {Fake.Ada} }} }} }}"), Message("assign", "assign"));
        yield return ("perform action of assign, unknown input", OnTypes("  - performAction: { message: assign, target: primary, inputs: { Nope: 1 } }"), Message("assign", "assign"));
        yield return ("perform action of SetState, known input", OnTypes("  - performAction: { message: SetState, inputs: { State: 1, Status: 2 } }"), Message("SetState", "SetState"));
        yield return ("perform action of SetState, unknown input", OnTypes("  - performAction: { message: SetState, inputs: { Nope: 1 } }"), Message("SetState", "SetState"));
        yield return ("perform action of an unknown message", OnTypes("  - performAction: { message: xrmv_Nothing }"), null);

        yield return ("custom activity with the workflow SDK", OnTypes(Normalize), Activity(sdk: true));
        yield return ("custom activity with the workflow SDK, unknown input", OnTypes(Normalize.Replace("Times: 2", "Nope: 2", StringComparison.Ordinal)), Activity(sdk: true));
        yield return ("custom activity without the workflow SDK", OnTypes(Normalize), Activity(sdk: false));
        yield return ("custom activity without the workflow SDK, inputs typed by their values, refused when read back",
            OnTypes(Normalize.Replace("Times: 2", "Times: { field: xrmv_integer }", StringComparison.Ordinal)), Activity(sdk: false));
    }

    // ---- text ------------------------------------------------------------------------------------------------------------

    /// <summary>A value of the compiled row with its CLR type name (S.2h1b, Decision 7).</summary>
    private static string Value(object? value) => value switch
    {
        null => "null",
        string s => "String:\"" + OneLine(s) + "\"",
        Guid g => "Guid:" + g.ToString("D"),
        EntityReference r => $"EntityReference:{r.LogicalName}:{r.Id:D}",
        IFormattable f => value.GetType().Name + ":" + f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name + ":" + value,
    };

    private static string OneLine(string text) => text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");

    // ---- the twin files --------------------------------------------------------------------------------------------------

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "xrmverse.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull("the repository root holds xrmverse.sln");
        return dir!.FullName;
    }

    /// <summary>
    /// Compares <paramref name="text"/> with <c>tests/fixtures/workflow-authoring-twin/{name}</c>: a missing file is written once and the
    /// test fails; an existing file is never rewritten.
    /// </summary>
    private static void AssertTwin(string name, string text)
    {
        var path = Path.Combine(RepoRoot(), "tests", "fixtures", TwinDirectory, name);
        var actual = Encoding.UTF8.GetBytes(text);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(actual);
            Assert.Fail($"twin file {name} written, review and commit");
        }

        // Compare as text first: a difference is readable; then the bytes.
        Encoding.UTF8.GetString(File.ReadAllBytes(path)).Should().Be(text);
        File.ReadAllBytes(path).Should().Equal(actual);
    }
}
