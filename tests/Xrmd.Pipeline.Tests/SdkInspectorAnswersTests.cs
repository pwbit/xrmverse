using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Reflection;
using FluentAssertions;
using Xrmd.Pipeline.Tests.Native;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Sandbox;

namespace Xrmd.Pipeline.Tests;

/// <summary>
/// The answers of the Microsoft SDK side of the plug-in type check (<see cref="PluginAssemblyLoader.IsPluginType"/> and
/// <see cref="PluginAssemblyLoader.IsWorkflowActivityType(byte[], string)"/>) for the compiled test assemblies.
/// </summary>
/// <remarks>Runs alone: it reads the test plug-in assemblies, whose copies <see cref="SandboxTests"/> counts.</remarks>
[Collection("default-context-dependency")]
public sealed class SdkInspectorAnswersTests
{
    private static readonly string[] Assemblies =
        ["Xrmd.TestPlugins", "Xrmd.TestPlugins.EarlyBound", "Xrmd.TestWorkflowActivities", "Xrmd.TestPlugins.Native", "Xrmd.TestPlugins.NativeSdk"];

    internal static byte[] BytesOf(string assembly) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, assembly + ".dll"));

    /// <summary>The full names (nested types <c>Outer+Inner</c>) of every type definition of the assembly but <c>&lt;Module&gt;</c>.</summary>
    internal static List<string> TypeNamesOf(byte[] content)
    {
        using var pe = new PEReader(new MemoryStream(content, writable: false));
        var reader = pe.GetMetadataReader();
        var names = new List<string>();
        foreach (var handle in reader.TypeDefinitions)
        {
            var name = AssemblyTypeWalk.FullName(reader, reader.GetTypeDefinition(handle));
            if (name != "<Module>") names.Add(name);
        }

        return names;
    }

    /// <summary>The types that answer true to <see cref="PluginAssemblyLoader.IsPluginType"/>, written from today's answers.</summary>
    private static readonly HashSet<string> PluginTypes =
    [
        "Xrmd.TestPlugins.CopyAttributePlugin",
        "Xrmd.TestPlugins.SetAttributePlugin",
        "Xrmd.TestPlugins.SetTypedAttributePlugin",
        "Xrmd.TestPlugins.ThrowPlugin",
        "Xrmd.TestPlugins.ThrowOnNamePlugin",
        "Xrmd.TestPlugins.CreateRecordPlugin",
        "Xrmd.TestPlugins.UpsertRecordPlugin",
        "Xrmd.TestPlugins.ContextRecorderPlugin",
        "Xrmd.TestPlugins.SharedVariablePlugin",
        "Xrmd.TestPlugins.UpdateSelfPlugin",
        "Xrmd.TestPlugins.UpdateAttributePlugin",
        "Xrmd.TestPlugins.TryRetrieveMissingPlugin",
        "Xrmd.TestPlugins.LateServiceCallPlugin",
        "Xrmd.TestPlugins.TryExecutePlugin",
        "Xrmd.TestPlugins.TypedResponsesPlugin",
        "Xrmd.TestPlugins.ForwardInputsPlugin",
        "Xrmd.TestPlugins.OutputChoicePlugin",
        "Xrmd.TestPlugins.TryBulkPlugin",
        "Xrmd.TestPlugins.CreateContactWithDuplicateDetectionPlugin",
        "Xrmd.TestPlugins.TryCreatePlugin",
        "Xrmd.TestPlugins.NonPipelineCallsPlugin",
        "Xrmd.TestPlugins.AccessMessagesPlugin",
        "Xrmd.TestPlugins.AccessValuesProbePlugin",
        "Xrmd.TestPlugins.AuditHistoryPlugin",
        "Xrmd.TestPlugins.MissingDependencyPlugin",
        "Xrmd.TestPlugins.TryCreateSystemManagedTeamPlugin",
        "Xrmd.TestPlugins.AddUserToRecordTeamPlugin",
        "Xrmd.TestPlugins.TryUpdateAsSameUserPlugin",
        "Xrmd.TestPlugins.EchoActionPlugin",
        "Xrmd.TestPlugins.CustomApiEchoPlugin",
        "Xrmd.TestPlugins.CustomApiWrongTypePlugin",
        "Xrmd.TestPlugins.OutputEditorPlugin",
        "Xrmd.TestPlugins.EnvironmentVariablePlugin",
        "Xrmd.TestPlugins.ReadSecretPlugin",
        "Xrmd.TestPlugins.MergeRecorderPlugin",
        "Xrmd.TestPlugins.InPlaceOptionPlugin",
        "Xrmd.TestPlugins.ThrowOnValuePlugin",
        "Xrmd.TestPlugins.TargetsEditPlugin",
        "Xrmd.TestPlugins.QueryPlugin",
        "Xrmd.TestPlugins.BridgeProbePlugin",
        "Xrmd.TestPlugins.ContextDumpPlugin",
        "Xrmd.TestPlugins.PluginBase",
        "Xrmd.TestPlugins.DerivedPlugin",
        "Xrmd.TestPlugins.AttributeOrderPlugin",
        "Xrmd.TestPlugins.NullElementPlugin",
        "Xrmd.TestPlugins.SetInputPlugin",
        "Xrmd.TestPlugins.SharedValuesPlugin",
        "Xrmd.TestPlugins.ChangeApiInputPlugin",
        "Xrmd.TestPlugins.EarlyBound.EarlyBoundLogPlugin",
    ];

    /// <summary>The types that answer true to <see cref="PluginAssemblyLoader.IsWorkflowActivityType(byte[], string)"/>, written from today's answers.</summary>
    private static readonly HashSet<string> WorkflowActivityTypes =
    [
        "Xrmd.TestWorkflowActivities.CreateTaskActivity",
        "Xrmd.TestWorkflowActivities.DescribeContextActivity",
        "Xrmd.TestWorkflowActivities.ThrowActivity",
        "Xrmd.TestWorkflowActivities.SleepActivity",
        "Xrmd.TestWorkflowActivities.EchoTypesActivity",
        "Xrmd.TestWorkflowActivities.DerivedActivity",
    ];

    [Fact]
    public void Answers_for_the_test_assemblies_are_todays()
    {
        var loader = new PluginAssemblyLoader();
        var asked = new HashSet<string>();
        foreach (var assembly in Assemblies)
        {
            var bytes = BytesOf(assembly);
            foreach (var name in TypeNamesOf(bytes).Concat(["Missing", ""]))
            {
                loader.IsPluginType(bytes, name).Should().Be(PluginTypes.Contains(name), $"IsPluginType of '{name}' in {assembly}");
                PluginAssemblyLoader.IsWorkflowActivityType(bytes, name).Should()
                    .Be(WorkflowActivityTypes.Contains(name), $"IsWorkflowActivityType of '{name}' in {assembly}");
                asked.Add(name);
            }
        }

        asked.Should().Contain(PluginTypes).And.Contain(WorkflowActivityTypes);
    }

    /// <summary>
    /// The metadata reads behind both checks (used when a reference the answer needs cannot be found) answer as reflection for
    /// every type of the test assemblies, nested ones named <c>Outer+Inner</c>: the same sets as
    /// <see cref="Answers_for_the_test_assemblies_are_todays"/>.
    /// </summary>
    [Fact]
    public void Nested_types_answer_alike_when_a_reference_does_not_resolve()
    {
        foreach (var assembly in Assemblies)
        {
            var bytes = BytesOf(assembly);
            foreach (var name in TypeNamesOf(bytes).Concat(["Missing", ""]))
            {
                PluginAssemblyLoader.ImplementsPluginByMetadata(bytes, name).Should()
                    .Be(PluginTypes.Contains(name), $"the metadata read of IsPluginType of '{name}' in {assembly}");
                PluginAssemblyLoader.DerivesFromCodeActivityByMetadata(bytes, name).Should()
                    .Be(WorkflowActivityTypes.Contains(name), $"the metadata read of IsWorkflowActivityType of '{name}' in {assembly}");
            }
        }

        // A public custom activity nested in a public class, and plug-ins whose names reflection escapes: the checks and their
        // metadata reads answer alike for every name, escaped or not.
        var crafted = new CraftedAssembly(sdk: true);
        var outer = crafted.AddClass("Outer");
        var activity = crafted.AddClass("Activity", TypeAttributes.NestedPublic, constructor: true);
        crafted.DeriveFromReference(activity, "System.Activities", "System.Activities", "CodeActivity");
        crafted.Nest(activity, outer);
        var inner = crafted.AddClass("In+ner", TypeAttributes.NestedPublic, implements: true, constructor: true);
        crafted.Nest(inner, outer);
        crafted.AddClass("a+b", implements: true, constructor: true);
        var content = crafted.ToBytes();
        var loader = new PluginAssemblyLoader();

        PluginAssemblyLoader.IsWorkflowActivityType(content, "Crafted.Outer+Activity").Should().BeTrue("the nested activity");
        PluginAssemblyLoader.DerivesFromCodeActivityByMetadata(content, "Crafted.Outer+Activity").Should().BeTrue("the nested activity");
        PluginAssemblyLoader.ImplementsPluginByMetadata(content, "Crafted.Outer+Activity").Should().BeFalse("the nested activity");
        loader.IsPluginType(content, @"Crafted.Outer+In\+ner").Should().BeTrue("the nested plug-in, named as reflection writes it");
        // Each name's answers are written out: in this project System.Activities does not resolve, so the activity check itself
        // answers from the metadata read and cannot be its oracle.
        foreach (var (name, isPlugin, isActivity) in new[]
                 {
                     ("Crafted.Outer", false, false), ("Crafted.Outer+Activity", false, true), (@"Crafted.Outer+In\+ner", true, false),
                     ("Crafted.Outer+In+ner", false, false), (@"Crafted.a\+b", true, false), ("Crafted.a+b", false, false),
                     ("Crafted.Activity", false, false),
                 })
        {
            loader.IsPluginType(content, name).Should().Be(isPlugin, $"IsPluginType of '{name}'");
            PluginAssemblyLoader.ImplementsPluginByMetadata(content, name).Should().Be(isPlugin, $"the metadata read of IsPluginType of '{name}'");
            PluginAssemblyLoader.IsWorkflowActivityType(content, name).Should().Be(isActivity, $"IsWorkflowActivityType of '{name}'");
            PluginAssemblyLoader.DerivesFromCodeActivityByMetadata(content, name).Should()
                .Be(isActivity, $"the metadata read of IsWorkflowActivityType of '{name}'");
        }
    }

    public static TheoryData<string, string> CraftedShapes() => new()
    {
        { "cyclic base chain", "Crafted.First" },
        { "self-nested type", "Crafted.Self" },
        { "mutually nested types", "Crafted.First" },
        { "10 000-deep base chain", "Crafted.Level9999" },
        { "cyclic generic base chain", "Crafted.First`1" },
        { "100 000-deep generic base chain", "Crafted.Level99999`1" },
        { "cyclic self-referenced base chain", "Crafted.First" },
        { "10 000-deep self-referenced base chain", "Crafted.Level9999" },
        { "10 000-deep self-referenced generic base chain", "Crafted.Level9999`1" },
        { "class derived from a cyclic generic base chain", "Crafted.Plugin" },
        { "class on a 10 000-deep generic base chain", "Crafted.Plugin" },
    };

    private static byte[] Crafted(string shape)
    {
        var crafted = new CraftedAssembly(sdk: true);
        switch (shape)
        {
            case "cyclic base chain":
                var first = crafted.NextRow;
                crafted.AddClass("First", baseRow: first + 1, implements: true, constructor: true);
                crafted.AddClass("Second", baseRow: first, implements: true, constructor: true);
                return crafted.ToBytes();
            case "self-nested type":
                var self = crafted.AddClass("Self", TypeAttributes.NestedPublic, implements: true, constructor: true);
                crafted.Nest(self, self);
                return crafted.ToBytes();
            case "mutually nested types":
                var a = crafted.AddClass("First", TypeAttributes.NestedPublic, implements: true, constructor: true);
                var b = crafted.AddClass("Second", TypeAttributes.NestedPublic, implements: true, constructor: true);
                crafted.Nest(a, b);
                crafted.Nest(b, a);
                return crafted.ToBytes();
            case "cyclic generic base chain":
                return CraftedAssembly.CyclicChain(CraftedAssembly.BaseForm.GenericInstance, sdk: true);
            case "100 000-deep generic base chain":
                return AssemblyTypeWalkTests.BaseChain(100_000, CraftedAssembly.BaseForm.GenericInstance);
            case "cyclic self-referenced base chain":
                return CraftedAssembly.CyclicChain(CraftedAssembly.BaseForm.SelfReference, sdk: true);
            case "10 000-deep self-referenced base chain":
                return AssemblyTypeWalkTests.BaseChain(10_000, CraftedAssembly.BaseForm.SelfReference, lastImplements: true);
            case "10 000-deep self-referenced generic base chain":
                return AssemblyTypeWalkTests.BaseChain(10_000, CraftedAssembly.BaseForm.SelfReferenceGenericInstance, lastImplements: true);
            case "class derived from a cyclic generic base chain":
                return CraftedAssembly.CyclicChain(CraftedAssembly.BaseForm.GenericInstance, sdk: true);
            case "class on a 10 000-deep generic base chain":
                return CraftedAssembly.LeafChain(10_000, CraftedAssembly.BaseForm.GenericInstance, sdk: true);
            default:
                return AssemblyTypeWalkTests.BaseChain(10_000);
        }
    }

    [Theory]
    [MemberData(nameof(CraftedShapes))]
    public async Task Crafted_cyclic_and_deep_sdk_assemblies_answer_false_quickly(string shape, string typeName)
    {
        var content = Crafted(shape);
        var loader = new PluginAssemblyLoader();

        (await Task.Run(() => loader.IsPluginType(content, typeName)).WaitAsync(TimeSpan.FromSeconds(5))).Should().BeFalse(shape);
        (await Task.Run(() => PluginAssemblyLoader.IsWorkflowActivityType(content, typeName)).WaitAsync(TimeSpan.FromSeconds(5)))
            .Should().BeFalse(shape);
    }

    /// <summary>
    /// Each form a compiler writes for a base class of the same assembly, with one base class and with a chain of three, and
    /// <c>CodeActivity</c> named in <c>System.Activities</c> (found in the host) or in an assembly that is nowhere (the metadata
    /// check answers).
    /// </summary>
    public static TheoryData<string, int, string> BaseChainsToBothRoots()
    {
        var data = new TheoryData<string, int, string>();
        foreach (var form in CraftedAssembly.AcceptedForms)
            foreach (var levels in new[] { 1, 3 })
                foreach (var activities in new[] { "System.Activities", "Xrmd.TestMissingDependency" })
                    data.Add(form.ToString(), levels, activities);
        return data;
    }

    /// <summary>
    /// A plug-in class and a custom workflow activity that reach <c>IPlugin</c> and <c>CodeActivity</c> only through base classes of
    /// the assembly, generic ones included, are accepted by both checks, whether reflection or the metadata check answers; the
    /// abstract bases are not.
    /// </summary>
    [Theory]
    [MemberData(nameof(BaseChainsToBothRoots))]
    public void Types_on_base_chains_of_the_assembly_answer_true(string formName, int levels, string activitiesAssembly)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        var content = CraftedAssembly.GenericBaseChains(levels, form, activitiesAssembly: activitiesAssembly);
        var loader = new PluginAssemblyLoader();
        var suffix = CraftedAssembly.IsGenericForm(form) ? "`1" : "";

        loader.IsPluginType(content, "Crafted.GenericPlugin").Should().BeTrue("the plug-in");
        PluginAssemblyLoader.IsWorkflowActivityType(content, "Crafted.GenericActivity").Should().BeTrue("the activity");
        PluginAssemblyLoader.IsWorkflowActivityType(content, "Crafted.ActivityLevel0" + suffix).Should().BeFalse("the abstract base");
        PluginAssemblyLoader.IsWorkflowActivityType(content, "Crafted.GenericPlugin").Should().BeFalse("the plug-in is no activity");
    }

    [Fact]
    public async Task Crafted_sdk_base_chain_at_the_limit_answers_true()
    {
        var content = AssemblyTypeWalkTests.BaseChain(AssemblyTypeWalk.MaxTypes);
        var loader = new PluginAssemblyLoader();

        (await Task.Run(() => loader.IsPluginType(content, "Crafted.Level63")).WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        loader.IsPluginType(content, "Crafted.Level0").Should().BeTrue();
        loader.IsPluginType(AssemblyTypeWalkTests.BaseChain(AssemblyTypeWalk.MaxTypes + 1), "Crafted.Level0").Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(AssemblyTypeWalkTests.BaseForms), MemberType = typeof(AssemblyTypeWalkTests))]
    public async Task Crafted_sdk_base_chain_at_the_limit_answers_true_in_each_base_form(string formName)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        var content = AssemblyTypeWalkTests.BaseChain(AssemblyTypeWalk.MaxTypes, form);
        var loader = new PluginAssemblyLoader();
        var last = "Crafted." + AssemblyTypeWalkTests.LevelName(AssemblyTypeWalk.MaxTypes - 1, form);

        (await Task.Run(() => loader.IsPluginType(content, last)).WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        loader.IsPluginType(content, "Crafted." + AssemblyTypeWalkTests.LevelName(0, form)).Should().BeTrue();
        loader.IsPluginType(AssemblyTypeWalkTests.BaseChain(AssemblyTypeWalk.MaxTypes + 1, form), last).Should().BeFalse();
    }

    /// <summary>
    /// A base class in a form compilers do not emit (<see cref="CraftedAssembly.RefusedForms"/>): both checks answer false for
    /// every type, a single derived class, a cyclic chain and a 10 000-deep chain whose last class lists the plug-in interface.
    /// Each content is checked in a child process (<c>Xrmd.Pipeline.CheckProbe</c>), which reports any other end of the checks.
    /// </summary>
    [Theory]
    [MemberData(nameof(AssemblyTypeWalkTests.OtherBaseForms), MemberType = typeof(AssemblyTypeWalkTests))]
    public async Task Base_class_in_a_form_compilers_do_not_emit_answers_false(string formName)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        var suffix = CraftedAssembly.IsGenericForm(form) ? "`1" : "";
        var shapes = new (byte[] Content, string[] Types)[]
        {
            (CraftedAssembly.LeafChain(2, form, sdk: true), ["Crafted.Plugin", "Crafted.Level0" + suffix]),
            (CraftedAssembly.CyclicChain(form, sdk: true), ["Crafted.First" + suffix, "Crafted.Second" + suffix, "Crafted.Plugin"]),
            (AssemblyTypeWalkTests.BaseChain(10_000, form, lastImplements: true), ["Crafted." + AssemblyTypeWalkTests.LevelName(9_999, form)]),
        };

        var answers = new List<string>();
        var expected = new List<string>();
        foreach (var (content, types) in shapes)
        {
            var (exitCode, output) = await CheckProbe.RunAsync(content, types);
            answers.Add($"exit code {exitCode}");
            answers.AddRange(output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            expected.Add("exit code 0");
            expected.AddRange(types.Select(t => $"{t} False False"));
        }

        answers.Should().Equal(expected, formName);
    }

    [Fact]
    public async Task Argument_of_a_generic_base_class_nested_past_the_limit_answers_false()
    {
        var answers = new List<string>();
        foreach (var arrays in new[] { AssemblyTypeWalk.MaxTypes, 500_000 })
        {
            var (exitCode, output) = await CheckProbe.RunAsync(CraftedAssembly.GenericInstanceOfNestedArrays(arrays, sdk: true), ["Crafted.Plugin"]);
            answers.Add($"{arrays}: exit code {exitCode}, {output.Trim()}");
        }

        answers.Should().Equal($"{AssemblyTypeWalk.MaxTypes}: exit code 0, Crafted.Plugin False False", "500000: exit code 0, Crafted.Plugin False False");
        var (_, within) = await CheckProbe.RunAsync(CraftedAssembly.GenericInstanceOfNestedArrays(AssemblyTypeWalk.MaxTypes - 1, sdk: true), ["Crafted.Plugin"]);
        within.Trim().Should().Be("Crafted.Plugin True False");
    }

    /// <summary>
    /// An interface listed as a type specification with a custom modifier, a form compilers do not emit: the type walk reads base
    /// classes only and accepts the assembly, and the metadata read of the interfaces cannot answer; both checks answer false. The
    /// content is checked in a child process (<c>Xrmd.Pipeline.CheckProbe</c>), which reports any other end of the checks.
    /// </summary>
    [Fact]
    public async Task Interface_written_with_a_modifier_answers_false()
    {
        var content = CraftedAssembly.InterfaceWithModifier(sdk: true);
        using (var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(content, writable: false)))
            AssemblyTypeWalk.IsBounded(pe.GetMetadataReader()).Should().BeTrue();

        var (exitCode, output) = await CheckProbe.RunAsync(content, ["Crafted.Plugin", "Crafted.IMarker"]);

        exitCode.Should().Be(0, output);
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Should().Equal("Crafted.Plugin False False", "Crafted.IMarker False False");
    }

    [Fact]
    public async Task Check_probe_answers_like_the_check()
    {
        var (exitCode, output) = await CheckProbe.RunAsync(BytesOf("Xrmd.TestPlugins"), ["Xrmd.TestPlugins.SetAttributePlugin", "Missing"]);

        exitCode.Should().Be(0, output);
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Should().Equal("Xrmd.TestPlugins.SetAttributePlugin True False", "Missing False False");
    }

    [Fact]
    public void Check_answers_from_the_metadata_when_a_reference_does_not_resolve()
    {
        // The base classes name the assembly itself through an assembly reference that no reference path holds.
        var crafted = new CraftedAssembly(sdk: true);
        var plugin = crafted.AddClass("Plugin", implements: true);
        crafted.AddClass("Derived", baseRow: plugin, form: CraftedAssembly.BaseForm.SelfReference);
        var other = crafted.AddClass("Other");
        crafted.AddClass("DerivedFromOther", baseRow: other, form: CraftedAssembly.BaseForm.SelfReference);
        var content = crafted.ToBytes();
        var loader = new PluginAssemblyLoader();

        loader.IsPluginType(content, "Crafted.Derived").Should().BeTrue();
        loader.IsPluginType(content, "Crafted.Plugin").Should().BeTrue();
        loader.IsPluginType(content, "Crafted.DerivedFromOther").Should().BeFalse();
        loader.IsPluginType(content, "Crafted.Missing").Should().BeFalse();
    }

    /// <summary>
    /// About 1 MB of metadata: 20 000 classes that share one name of 250 000 characters, nested in one class or at the top
    /// level, and <c>Derived</c>, derived from that name through a reference that no reference path holds, so the check answers
    /// from the metadata. The shared name is decoded once.
    /// </summary>
    [Theory]
    [InlineData(true, "plugin")]
    [InlineData(false, "plugin")]
    [InlineData(true, "activity")]
    [InlineData(false, "activity")]
    public async Task Classes_sharing_one_long_name_are_checked_promptly(bool nested, string check)
    {
        var (content, _, _) = CraftedAssembly.TypesSharingOneLongName(20_000, 250_000, nested);
        content.Length.Should().BeGreaterThan(500_000);
        var loader = new PluginAssemblyLoader();

        var (answer, allocated) = await MeasuredAsync(() => check == "plugin"
            ? loader.IsPluginType(content, "Crafted.Derived")
            : PluginAssemblyLoader.IsWorkflowActivityType(content, "Crafted.Derived"));

        answer.Should().BeFalse();
        allocated.Should().BeLessThan(AssemblyTypeWalkTests.MaxAllocated);
    }

    /// <summary>
    /// 30 000 assembly references that share one name of 400 000 characters, ahead of the reference to the core assembly: the
    /// check reads the shared name once on its way to the core assembly.
    /// </summary>
    [Theory]
    [InlineData("plugin", true)]
    [InlineData("activity", false)]
    public async Task References_sharing_one_long_name_are_checked_promptly(string check, bool expected)
    {
        var content = CraftedAssembly.ReferencesSharingOneLongName(30_000, 400_000, sdk: true, first: true);
        content.Length.Should().BeGreaterThan(500_000);
        var loader = new PluginAssemblyLoader();

        var (answer, allocated) = await MeasuredAsync(() => check == "plugin"
            ? loader.IsPluginType(content, "Crafted.Plugin")
            : PluginAssemblyLoader.IsWorkflowActivityType(content, "Crafted.Plugin"));

        answer.Should().Be(expected);
        allocated.Should().BeLessThan(AssemblyTypeWalkTests.MaxAllocated);
    }

    /// <summary>
    /// 30 000 assembly references that share one name of 400 000 characters: each is listed as missing, and the shared name is
    /// read and looked up once.
    /// </summary>
    [Fact]
    public async Task Missing_references_sharing_one_long_name_are_listed_promptly()
    {
        var content = CraftedAssembly.ReferencesSharingOneLongName(30_000, 400_000, sdk: true);
        var name = new string('r', 400_000);

        var (missing, allocated) = await MeasuredAsync(() => PluginAssemblyLoader.MissingReferences(content));

        missing.Count(n => string.Equals(n, name, StringComparison.Ordinal)).Should().Be(30_000);
        missing.Where(n => n.Length != name.Length).Should().Equal(SmallMissingReferences());
        allocated.Should().BeLessThan(AssemblyTypeWalkTests.MaxAllocated);
    }

    /// <summary>The references of a crafted Microsoft SDK assembly, other than its long-named ones, that are missing here.</summary>
    private static IReadOnlyList<string> SmallMissingReferences() =>
        PluginAssemblyLoader.MissingReferences(CraftedAssembly.ReferencesSharingOneLongName(0, 1, sdk: true));

    /// <summary><paramref name="check"/> within <see cref="AssemblyTypeWalkTests.Promptly"/>, with the bytes it allocates.</summary>
    private static async Task<(T Answer, long Allocated)> MeasuredAsync<T>(Func<T> check) =>
        await Task.Run(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var answer = check();
            return (answer, GC.GetAllocatedBytesForCurrentThread() - before);
        }).WaitAsync(AssemblyTypeWalkTests.Promptly);

    [Fact]
    public void Check_loads_no_copy()
    {
        var loader = new PluginAssemblyLoader();
        var plugins = TestPluginAssembly.Rebuilt(TestPluginAssembly.Bytes);
        var earlyBound = TestPluginAssembly.Rebuilt(TestPluginAssembly.EarlyBoundBytes);
        // The metadata reader's own assemblies are loaded once per process, by any earlier metadata read.
        PluginAssemblyLoader.IsWorkflowActivityType(TestPluginAssembly.Bytes, "Xrmd.TestPlugins.SetAttributePlugin").Should().BeFalse();
        var copies = PluginAssemblyLoader.LiveCopyCount;
        var contexts = ContextNames();
        var assemblies = AppDomain.CurrentDomain.GetAssemblies().Length;

        loader.IsPluginType(plugins, "Xrmd.TestPlugins.SetAttributePlugin").Should().BeTrue();
        loader.IsPluginType(earlyBound, "Xrmd.TestPlugins.EarlyBound.EarlyBoundLogPlugin").Should().BeTrue();

        PluginAssemblyLoader.LiveCopyCount.Should().Be(copies);
        ContextNames().Should().Equal(contexts);
        AppDomain.CurrentDomain.GetAssemblies().Length.Should().Be(assemblies);
    }

    private static List<string> ContextNames() =>
        System.Runtime.Loader.AssemblyLoadContext.All.Select(c => c.Name ?? "").Order(StringComparer.Ordinal).ToList();
}
