using System.Reflection;
using FluentAssertions;
using Xrmd.Cli.Plugins;
using Xrmd.Pipeline.Tests.Native;

namespace Xrmd.Cli.Tests;

public sealed class AssemblyInspectorTests
{
    private static string TestPluginsPath => Path.Combine(AppContext.BaseDirectory, "Xrmd.TestPlugins.dll");

    [Fact]
    public void Inspect_finds_IPlugin_types_without_loading()
    {
        var before = AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == "Xrmd.TestPlugins");

        var info = AssemblyInspector.Inspect(TestPluginsPath);

        info.Name.Should().Be("Xrmd.TestPlugins");
        info.Version.Should().Be(new Version(1, 0, 0, 0));
        info.Culture.Should().Be("neutral");
        info.PublicKeyToken.Should().MatchRegex("^[0-9a-f]{16}$");
        info.PluginTypes.Should().Contain(["Xrmd.TestPlugins.SetAttributePlugin", "Xrmd.TestPlugins.ThrowPlugin"]);
        info.PluginTypes.Should().NotContain("Xrmd.TestPlugins.NotAPlugin");
        AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == "Xrmd.TestPlugins").Should().Be(before, "the inspector must not load into the default context");
    }

    [Fact]
    public void Inspect_of_a_file_that_is_not_an_assembly_is_a_usage_error()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllText(path, "not an assembly");
        try
        {
            var act = () => AssemblyInspector.Inspect(path);
            act.Should().Throw<CliException>().Which.ExitCode.Should().Be(ExitCodes.Usage);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Inspect_finds_a_plugin_derived_from_an_abstract_IPlugin_base_and_skips_the_abstract_base(bool withSdk)
    {
        var info = AssemblyInspector.Inspect(TestPluginsPath, withSdk);

        info.PluginTypes.Should().Contain("Xrmd.TestPlugins.DerivedPlugin");
        info.PluginTypes.Should().Contain("Xrmd.TestPlugins.SetAttributePlugin");
        info.PluginTypes.Should().NotContain("Xrmd.TestPlugins.PluginBase");
        info.PluginTypes.Should().NotContain("Xrmd.TestPlugins.NotAPlugin");
    }

    /// <summary>The native plug-in types of <c>Xrmd.TestPlugins.Native.dll</c>, as the server's kind reader lists them (S.4a, Decision 12).</summary>
    private static readonly string[] NativeTypes =
    [
        "StampDescription", "Refuses", "Crashes", "LogsContext", "CreatesContact", "CreatesInParallel", "TouchesItself",
        "WaitsPastTheTimeout", "UpdatesAfterCommit", "EchoApi", "WhoAmI", "ThrowsInConstructor", "PassesAForeignValue", "Derived",
        "SwallowsAFailedCall", "ReturnsNoTask", "CancelsItsOwnCall", "WaitsOnItsToken", "CreatesContactBoth", "CopiesColumn", "SharedValues", "ChangesApiInput",
        "QueriesTyped", "AnswersRecordCalls",
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Native_types_are_listed(bool withSdk)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Xrmd.TestPlugins.Native.dll");

        var info = AssemblyInspector.Inspect(path, withSdk);

        info.Name.Should().Be("Xrmd.TestPlugins.Native");
        info.Version.Should().Be(new Version(1, 0, 0, 0));
        info.Culture.Should().Be("neutral");
        info.PublicKeyToken.Should().BeEmpty();
        info.IsNative.Should().BeTrue();
        info.PluginTypes.Should().BeEquivalentTo(NativeTypes.Select(t => "Xrmd.TestPlugins.Native." + t));
        info.PluginTypes.Should().BeInAscendingOrder(StringComparer.Ordinal);
        AssemblyInspector.InspectByMetadata(path).Should().BeEquivalentTo(info);
    }

    [Fact]
    public void Sdk_assembly_is_not_native()
    {
        AssemblyInspector.Inspect(TestPluginsPath).IsNative.Should().BeFalse();
        AssemblyInspector.InspectByMetadata(TestPluginsPath).IsNative.Should().BeFalse();
    }

    [Fact]
    public async Task Register_of_an_assembly_without_plugin_types_names_both_interfaces()
    {
        using var cli = new TestCli();
        // The CLI's own assembly: a .NET assembly with no plug-in type of either kind.
        var path = typeof(CliApp).Assembly.Location;

        var code = await cli.RunAsync("plugin", "register", path);

        code.Should().Be(ExitCodes.Usage, cli.Err.ToString());
        cli.Err.ToString().Should().Contain(
            $"'{Path.GetFileName(path)}' contains no public, non-abstract class that implements Microsoft.Xrm.Sdk.IPlugin or Xrmd.Plugins.IXrmPlugin, or derives from System.Activities.CodeActivity.");
        cli.Handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void InspectByMetadata_matches_Inspect()
    {
        var expected = AssemblyInspector.Inspect(TestPluginsPath);

        var info = AssemblyInspector.InspectByMetadata(TestPluginsPath);

        info.Should().BeEquivalentTo(expected);
    }

    // Assemblies whose metadata a compiler never emits: the inspector bounds nesting and base chains as the server does, and
    // refuses them as files it cannot read (S.4a, Decision 12).

    [Fact]
    public async Task A_type_nested_in_itself_is_a_usage_error()
    {
        var crafted = new CraftedAssembly();
        var type = crafted.AddClass("Self", TypeAttributes.NestedPublic, implements: true, constructor: true);
        crafted.Nest(type, type);

        await InspectRefusedAsync(crafted.ToBytes());
    }

    [Fact]
    public async Task Two_types_nested_in_each_other_are_a_usage_error()
    {
        var crafted = new CraftedAssembly();
        var first = crafted.AddClass("First", TypeAttributes.NestedPublic, implements: true, constructor: true);
        var second = crafted.AddClass("Second", TypeAttributes.NestedPublic);
        crafted.Nest(first, second);
        crafted.Nest(second, first);

        await InspectRefusedAsync(crafted.ToBytes());
    }

    [Fact]
    public async Task Two_classes_derived_from_each_other_are_a_usage_error()
    {
        var crafted = new CraftedAssembly();
        var first = crafted.NextRow;
        crafted.AddClass("First", baseRow: first + 1, constructor: true);
        crafted.AddClass("Second", baseRow: first, constructor: true);

        await InspectRefusedAsync(crafted.ToBytes());
    }

    [Fact]
    public async Task A_base_chain_over_the_limit_is_a_usage_error()
    {
        await InspectRefusedAsync(BaseChain(AssemblyInspector.MaxTypeDepth + 1));
        await InspectRefusedAsync(BaseChain(150_000));
    }

    [Fact]
    public async Task A_base_chain_at_the_limit_is_read()
    {
        var info = await InspectPromptlyAsync(BaseChain(AssemblyInspector.MaxTypeDepth));

        info.IsNative.Should().BeTrue();
        info.PluginTypes.Should().HaveCount(AssemblyInspector.MaxTypeDepth - 1)
            .And.Contain("Crafted.Level1").And.Contain("Crafted.Level" + (AssemblyInspector.MaxTypeDepth - 1));
    }

    /// <summary>Every way a base class names a class of the same assembly, for a native and for a Microsoft SDK assembly.</summary>
    public static TheoryData<string, bool> BaseFormsOfBothKinds()
    {
        var data = new TheoryData<string, bool>();
        foreach (var form in CraftedAssembly.AcceptedForms)
        {
            data.Add(form.ToString(), false);
            data.Add(form.ToString(), true);
        }

        return data;
    }

    /// <summary>The ways metadata can write a base class that compilers do not emit, for a native and for a Microsoft SDK assembly.</summary>
    public static TheoryData<string, bool> OtherBaseFormsOfBothKinds()
    {
        var data = new TheoryData<string, bool>();
        foreach (var form in CraftedAssembly.RefusedForms)
        {
            data.Add(form.ToString(), false);
            data.Add(form.ToString(), true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(OtherBaseFormsOfBothKinds))]
    public async Task A_base_class_in_a_form_compilers_do_not_emit_is_a_usage_error(string formName, bool sdk)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        // The cyclic chain through the command itself, in a process of its own: any other end of the read shows as its exit code.
        var (exitCode, output) = await RegisterInChildProcessAsync(CraftedAssembly.CyclicChain(form, sdk));
        exitCode.Should().Be(ExitCodes.Usage, output);
        output.Should().Contain("is not a .NET assembly: The type tables of the assembly cannot be read.");
        await InspectRefusedAsync(CraftedAssembly.LeafChain(2, form, sdk));
        await InspectRefusedAsync(CraftedAssembly.LeafChain(10_000, form, sdk));
    }

    [Fact]
    public async Task An_interface_written_with_a_modifier_is_a_usage_error()
    {
        // A form compilers do not emit: the metadata read of the interfaces cannot answer for it.
        var content = CraftedAssembly.InterfaceWithModifier(sdk: true);
        var (exitCode, output) = await RegisterInChildProcessAsync(content);
        exitCode.Should().Be(ExitCodes.Usage, output);
        output.Should().Contain("is not a .NET assembly: ");

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(path, content);
        try
        {
            var act = () => Task.Run(() => AssemblyInspector.Inspect(path, withSdk: true)).WaitAsync(TimeSpan.FromSeconds(10));
            (await act.Should().ThrowAsync<CliException>()).Which.ExitCode.Should().Be(ExitCodes.Usage);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [MemberData(nameof(BaseFormsOfBothKinds))]
    public async Task A_cyclic_base_chain_is_a_usage_error_in_each_base_form(string formName, bool sdk)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        await InspectRefusedAsync(CraftedAssembly.CyclicChain(form, sdk));
    }

    [Theory]
    [MemberData(nameof(BaseFormsOfBothKinds))]
    public async Task A_base_chain_over_the_limit_is_a_usage_error_in_each_base_form(string formName, bool sdk)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        await InspectRefusedAsync(CraftedAssembly.LeafChain(AssemblyInspector.MaxTypeDepth + 1, form, sdk));
        await InspectRefusedAsync(CraftedAssembly.LeafChain(100_000, form, sdk));
    }

    /// <summary>
    /// <see cref="BaseFormsOfBothKinds"/> but a Microsoft SDK assembly whose base classes name the assembly itself: the
    /// <see cref="System.Reflection.MetadataLoadContext"/> read cannot resolve that reference by its file.
    /// </summary>
    public static TheoryData<string, bool> ReadableBaseForms()
    {
        var data = new TheoryData<string, bool>();
        foreach (var form in CraftedAssembly.AcceptedForms)
        {
            data.Add(form.ToString(), false);
            if (form is CraftedAssembly.BaseForm.Definition or CraftedAssembly.BaseForm.GenericInstance) data.Add(form.ToString(), true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ReadableBaseForms))]
    public async Task A_base_chain_at_the_limit_is_read_in_each_base_form(string formName, bool sdk)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        var info = await InspectPromptlyAsync(CraftedAssembly.LeafChain(AssemblyInspector.MaxTypeDepth, form, sdk));

        info.IsNative.Should().Be(!sdk);
        info.PluginTypes.Should().Equal("Crafted.Plugin");
    }

    [Fact]
    public async Task Nesting_over_the_limit_is_a_usage_error()
    {
        await InspectRefusedAsync(Nesting(AssemblyInspector.MaxTypeDepth + 1));
    }

    [Fact]
    public async Task Nesting_at_the_limit_is_read()
    {
        var info = await InspectPromptlyAsync(Nesting(AssemblyInspector.MaxTypeDepth));

        info.PluginTypes.Should().ContainSingle().Which.Should().Be(
            "Crafted.Level0" + string.Concat(Enumerable.Range(1, AssemblyInspector.MaxTypeDepth - 1).Select(i => "+Level" + i)));
    }

    /// <summary>An abstract public class that implements the plug-in interface and <paramref name="length"/> - 1 public classes each derived from the one before.</summary>
    private static byte[] BaseChain(int length)
    {
        var crafted = new CraftedAssembly();
        var previous = crafted.AddClass("Level0", implements: true, isAbstract: true);
        for (var i = 1; i < length; i++) previous = crafted.AddClass("Level" + i, baseRow: previous, constructor: true);
        return crafted.ToBytes();
    }

    /// <summary><paramref name="depth"/> public classes, each nested in the one before; the innermost implements the plug-in interface.</summary>
    private static byte[] Nesting(int depth)
    {
        var crafted = new CraftedAssembly();
        var previous = crafted.AddClass("Level0");
        for (var i = 1; i < depth; i++)
        {
            var last = i == depth - 1;
            var type = crafted.AddClass("Level" + i, TypeAttributes.NestedPublic, implements: last, constructor: last);
            crafted.Nest(type, previous);
            previous = type;
        }

        return crafted.ToBytes();
    }

    // Many rows that share one long name: the inspector reads the name once, as the server does (S.4b, Decision 9).

    /// <summary>
    /// 20 000 plug-in classes that share one name of 150 000 characters, nested in one class or at the top level, of each kind;
    /// for the Microsoft SDK kind with and without the SDK assembly (without it, each class is decided from the metadata).
    /// </summary>
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    public async Task Plugin_types_sharing_one_long_name_are_inspected_promptly(bool nested, bool sdk, bool withSdk)
    {
        var content = CraftedAssembly.PluginTypesSharingOneLongName(20_000, 150_000, nested, sdk);
        var expected = "Crafted." + (nested ? "Outer+" : "") + new string('n', 150_000);

        var info = await InspectMeasuredAsync(content, withSdk);

        info.IsNative.Should().Be(!sdk);
        info.PluginTypes.Should().HaveCount(20_000);
        info.PluginTypes.All(name => string.Equals(name, expected, StringComparison.Ordinal)).Should().BeTrue();
    }

    /// <summary>30 000 assembly references that share one name of 400 000 characters, ahead of the core and plug-in references, of each kind.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task References_sharing_one_long_name_are_inspected_promptly(bool sdk)
    {
        var content = CraftedAssembly.ReferencesSharingOneLongName(30_000, 400_000, sdk, first: true);

        var info = await InspectMeasuredAsync(content, withSdk: true);

        info.IsNative.Should().Be(!sdk);
        info.PluginTypes.Should().Equal("Crafted.Plugin");
    }

    /// <summary>A plug-in class whose name reflection escapes is listed as reflection writes it when the SDK assembly resolves.</summary>
    [Fact]
    public async Task A_plugin_name_reflection_escapes_is_written_as_reflection_writes_it()
    {
        var info = await InspectEscapedNameAsync(withSdk: true);

        info.PluginTypes.Should().Equal(@"Crafted.a\+b");
    }

    /// <summary>
    /// Without the SDK assembly, a plug-in class whose name reflection escapes is not listed: the metadata is searched for the
    /// name as reflection writes it, which no type definition has. Compilers do not emit such names.
    /// </summary>
    [Fact]
    public async Task A_plugin_name_reflection_escapes_is_not_listed_when_decided_from_the_metadata()
    {
        var info = await InspectEscapedNameAsync(withSdk: false);

        info.PluginTypes.Should().BeEmpty();
    }

    /// <summary>Inspects an assembly of the Microsoft SDK kind whose one plug-in class is named <c>a+b</c>.</summary>
    private static async Task<InspectedAssembly> InspectEscapedNameAsync(bool withSdk)
    {
        var crafted = new CraftedAssembly(sdk: true);
        crafted.AddClass("a+b", implements: true, constructor: true);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(path, crafted.ToBytes());
        try
        {
            return AssemblyInspector.Inspect(path, withSdk);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// Reference names that take more than the budget of the metadata to read (many long names, each the end of one string) are
    /// a usage error, read as a file or from its metadata alone.
    /// </summary>
    [Fact]
    public async Task Reference_names_over_the_budget_are_a_usage_error()
    {
        var content = CraftedAssembly.ReferencesNamedBySuffixes(200, 20_000, sdk: true);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(path, content);
        try
        {
            var act = () => Task.Run(() => AssemblyInspector.Inspect(path, withSdk: true)).WaitAsync(Promptly);

            var error = (await act.Should().ThrowAsync<CliException>()).Which;
            error.ExitCode.Should().Be(ExitCodes.Usage);
            error.Message.Should().Be($"'{path}' is not a .NET assembly: The type tables of the assembly cannot be read.");
            var byMetadata = () => Task.Run(() => AssemblyInspector.InspectByMetadata(path)).WaitAsync(Promptly);
            var metadataError = (await byMetadata.Should().ThrowAsync<CliException>()).Which;
            metadataError.ExitCode.Should().Be(ExitCodes.Usage);
            metadataError.Message.Should().Be(error.Message);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// A plug-in class of the second module of a two-module assembly is listed by its own name, beside the class of the manifest
    /// module, when the SDK assembly resolves; without it, the metadata of the manifest module decides, which lists its own class.
    /// </summary>
    [Theory]
    [InlineData(true, new[] { "Crafted.First", "Crafted.Second" })]
    [InlineData(false, new[] { "Crafted.First" })]
    public async Task A_plugin_type_of_a_second_module_is_named_from_its_own_module(bool withSdk, string[] expected)
    {
        var folder = Directory.CreateTempSubdirectory("xrmd-cli-modules-").FullName;
        try
        {
            var (manifest, module) = CraftedAssembly.TwoModules("Second.netmodule");
            var path = Path.Combine(folder, "Crafted.dll");
            await File.WriteAllBytesAsync(path, manifest);
            await File.WriteAllBytesAsync(Path.Combine(folder, "Second.netmodule"), module);

            var info = AssemblyInspector.Inspect(path, withSdk);

            info.PluginTypes.Should().Equal(expected);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>
    /// A plug-in class derived from a class of an assembly that is neither beside the file nor in the runtime or SDK folders is
    /// read from the metadata, as the server's check reads it: the class lists <c>IPlugin</c> itself, so it is a plug-in type.
    /// </summary>
    [Fact]
    public async Task A_base_class_in_a_missing_assembly_is_read_from_the_metadata()
    {
        var crafted = new CraftedAssembly(sdk: true);
        crafted.DeriveFromReference(crafted.AddClass("Plugin", implements: true, constructor: true), "Xrmd.TestMissingDependency", "Missing", "Base");
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(path, crafted.ToBytes());
        try
        {
            AssemblyInspector.Inspect(path, withSdk: true).PluginTypes.Should().Equal("Crafted.Plugin");
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// Read from the metadata, a class that implements an interface of its own assembly, which lists
    /// <c>Microsoft.Xrm.Sdk.IPlugin</c>, is no plug-in type: the server reads the interfaces the class and its base classes list.
    /// </summary>
    [Fact]
    public async Task Metadata_fallback_ignores_an_own_interface_that_lists_IPlugin()
    {
        var crafted = new CraftedAssembly(sdk: true);
        var own = crafted.AddInterface("IOwnPlugin", implements: true);
        crafted.Implement(crafted.AddClass("Plugin", constructor: true), own);

        var info = await InspectWithoutSdkAsync(crafted.ToBytes());

        info.PluginTypes.Should().BeEmpty();
    }

    /// <summary>
    /// Read from the metadata, a class that lists an <c>IPlugin</c> of another namespace, <c>Microsoft.Xrm.Sdk.IPlugin</c> of an
    /// assembly other than <c>Microsoft.Xrm.Sdk</c>, or a reference whose namespace and name only join into that full name, is no
    /// plug-in type, as on the server.
    /// </summary>
    [Fact]
    public async Task Metadata_fallback_ignores_an_IPlugin_of_another_namespace_or_assembly()
    {
        var crafted = new CraftedAssembly(sdk: true);
        crafted.ImplementReference(crafted.AddClass("OtherNamespace", constructor: true), null, "Other", "IPlugin");
        crafted.ImplementReference(crafted.AddClass("OtherAssembly", constructor: true), "Other", "Microsoft.Xrm.Sdk", "IPlugin");
        crafted.ImplementReference(crafted.AddClass("SplitNames", constructor: true), null, "Microsoft.Xrm", "Sdk.IPlugin");

        var info = await InspectWithoutSdkAsync(crafted.ToBytes());

        info.PluginTypes.Should().BeEmpty();
    }

    /// <summary>Read from the metadata, the compiled test assemblies list the types reflection lists.</summary>
    [Theory]
    [InlineData("Xrmd.TestPlugins")]
    [InlineData("Xrmd.TestPlugins.EarlyBound")]
    [InlineData("Xrmd.TestWorkflowActivities")]
    public void Metadata_fallback_lists_what_the_server_accepts(string assembly)
    {
        var path = Path.Combine(AppContext.BaseDirectory, assembly + ".dll");
        var expected = AssemblyInspector.Inspect(path, withSdk: true).PluginTypes;

        expected.Should().NotBeEmpty();
        AssemblyInspector.Inspect(path, withSdk: false).PluginTypes.Should().Equal(expected);
        AssemblyInspector.InspectByMetadata(path).PluginTypes.Should().Equal(expected);
    }

    /// <summary>
    /// Inspects <paramref name="content"/> from a file without the SDK assembly (the metadata answers) and from its metadata alone,
    /// which reads the same.
    /// </summary>
    private static async Task<InspectedAssembly> InspectWithoutSdkAsync(byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(path, content);
        try
        {
            var info = AssemblyInspector.Inspect(path, withSdk: false);
            AssemblyInspector.InspectByMetadata(path).Should().BeEquivalentTo(info);
            return info;
        }
        finally { File.Delete(path); }
    }

    /// <summary>The custom workflow activities of <c>Xrmd.TestWorkflowActivities</c>: its concrete classes that derive from <c>CodeActivity</c>.</summary>
    private static readonly string[] TestActivities =
    [
        "Xrmd.TestWorkflowActivities.CreateTaskActivity", "Xrmd.TestWorkflowActivities.DerivedActivity",
        "Xrmd.TestWorkflowActivities.DescribeContextActivity", "Xrmd.TestWorkflowActivities.EchoTypesActivity",
        "Xrmd.TestWorkflowActivities.SleepActivity", "Xrmd.TestWorkflowActivities.ThrowActivity",
    ];

    /// <summary>
    /// An assembly of custom workflow activities, whose base class <c>System.Activities.CodeActivity</c> is in none of the folders
    /// the inspector reads, lists the types the server accepts: the concrete classes that derive from <c>CodeActivity</c>, directly
    /// or through a base class of the assembly (not the abstract base, not the class that is neither); the metadata alone reads the
    /// same.
    /// </summary>
    [Fact]
    public void A_custom_workflow_activity_assembly_lists_its_activities()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Xrmd.TestWorkflowActivities.dll");

        var info = AssemblyInspector.Inspect(path, withSdk: true);

        info.Name.Should().Be("Xrmd.TestWorkflowActivities");
        info.PluginTypes.Should().Equal(TestActivities);
        info.IsNative.Should().BeFalse();
        AssemblyInspector.InspectByMetadata(path).Should().BeEquivalentTo(info);
    }

    /// <summary>
    /// An assembly with a plug-in class and a custom workflow activity (a class derived from <c>System.Activities.CodeActivity</c>
    /// of an assembly that is not beside it) lists both, with or without the SDK assembly, and the metadata alone reads the same.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_assembly_of_plugins_and_custom_activities_lists_both(bool withSdk)
    {
        var crafted = new CraftedAssembly(sdk: true);
        crafted.AddClass("Plugin", implements: true, constructor: true);
        crafted.DeriveFromReference(crafted.AddClass("Activity", constructor: true), "System.Activities", "System.Activities", "CodeActivity");
        crafted.AddClass("Neither", constructor: true);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(path, crafted.ToBytes());
        try
        {
            AssemblyInspector.Inspect(path, withSdk).PluginTypes.Should().Equal("Crafted.Activity", "Crafted.Plugin");
            AssemblyInspector.InspectByMetadata(path).PluginTypes.Should().Equal("Crafted.Activity", "Crafted.Plugin");
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// Every way a compiler writes a base class of the same assembly (<see cref="CraftedAssembly.AcceptedForms"/>), with one base
    /// class and with a chain of three.
    /// </summary>
    public static TheoryData<string, int> BaseChainsOfEachForm()
    {
        var data = new TheoryData<string, int>();
        foreach (var form in CraftedAssembly.AcceptedForms)
        {
            data.Add(form.ToString(), 1);
            data.Add(form.ToString(), 3);
        }

        return data;
    }

    /// <summary>
    /// A plug-in class that lists no interface itself and derives from a generic class of the assembly that lists <c>IPlugin</c>
    /// (<c>class GenericPlugin : PluginBase&lt;object&gt;</c>) is listed, with or without the SDK assembly, and the metadata alone
    /// reads the same.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_plugin_with_a_generic_base_class_is_listed(bool withSdk)
    {
        var path = await AloneAsync(CraftedAssembly.GenericBaseChains(1, activity: false));
        try
        {
            AssemblyInspector.Inspect(path, withSdk).PluginTypes.Should().Equal("Crafted.GenericPlugin");
            AssemblyInspector.InspectByMetadata(path).PluginTypes.Should().Equal("Crafted.GenericPlugin");
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
    }

    /// <summary>
    /// A custom workflow activity that derives from a generic class of the assembly derived from <c>System.Activities.CodeActivity</c>
    /// (<c>class GenericActivity : ActivityBase&lt;object&gt;</c>) is listed, though <c>System.Activities</c> is not beside it, and
    /// the metadata alone reads the same.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_custom_activity_with_a_generic_base_class_is_listed(bool withSdk)
    {
        var path = await AloneAsync(CraftedAssembly.GenericBaseChains(1, plugin: false));
        try
        {
            AssemblyInspector.Inspect(path, withSdk).PluginTypes.Should().Equal("Crafted.GenericActivity");
            AssemblyInspector.InspectByMetadata(path).PluginTypes.Should().Equal("Crafted.GenericActivity");
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
    }

    /// <summary>
    /// A plug-in class and a custom workflow activity that reach <c>IPlugin</c> and <c>CodeActivity</c> through one base class or a
    /// chain of three of the assembly, in each form a compiler writes, are both listed by every read: the reflection read with and
    /// without the SDK assembly, and the metadata alone.
    /// </summary>
    [Theory]
    [MemberData(nameof(BaseChainsOfEachForm))]
    public async Task Plugins_and_custom_activities_on_base_chains_of_the_assembly_are_listed_by_every_read(string formName, int levels)
    {
        var form = Enum.Parse<CraftedAssembly.BaseForm>(formName);
        var path = await AloneAsync(CraftedAssembly.GenericBaseChains(levels, form));
        try
        {
            string[] expected = ["Crafted.GenericActivity", "Crafted.GenericPlugin"];
            AssemblyInspector.Inspect(path, withSdk: true).PluginTypes.Should().Equal(expected, "with the SDK assembly");
            AssemblyInspector.Inspect(path, withSdk: false).PluginTypes.Should().Equal(expected, "without the SDK assembly");
            AssemblyInspector.InspectByMetadata(path).PluginTypes.Should().Equal(expected, "from the metadata");
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
    }

    /// <summary>
    /// A generic base chain longer than <see cref="AssemblyInspector.MaxTypeDepth"/> is not dropped from the list: it is the usage
    /// error of a file whose types cannot be read, from every read.
    /// </summary>
    [Fact]
    public async Task A_generic_base_chain_over_the_limit_is_a_usage_error()
    {
        await InspectRefusedAsync(CraftedAssembly.GenericBaseChains(AssemblyInspector.MaxTypeDepth, activity: false));
        await InspectRefusedAsync(CraftedAssembly.GenericBaseChains(AssemblyInspector.MaxTypeDepth, plugin: false));
    }

    /// <summary>Writes <paramref name="content"/> as <c>Crafted.dll</c>, alone in a new temporary folder; returns its path.</summary>
    private static async Task<string> AloneAsync(byte[] content)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("xrmd-cli-alone-").FullName, "Crafted.dll");
        await File.WriteAllBytesAsync(path, content);
        return path;
    }

    /// <summary>
    /// A module of a multi-module assembly that is not beside it cannot be answered from the metadata of the manifest module
    /// either: it is a usage error that names the module.
    /// </summary>
    [Fact]
    public async Task A_missing_module_of_the_assembly_is_a_usage_error()
    {
        var folder = Directory.CreateTempSubdirectory("xrmd-cli-modules-").FullName;
        try
        {
            var (manifest, _) = CraftedAssembly.TwoModules("Second.netmodule");
            var path = Path.Combine(folder, "Crafted.dll");
            await File.WriteAllBytesAsync(path, manifest);

            var act = () => AssemblyInspector.Inspect(path, withSdk: true);

            var error = act.Should().Throw<CliException>().Which;
            error.ExitCode.Should().Be(ExitCodes.Usage);
            error.Message.Should().Be($"'{path}' cannot be read: its module 'Second.netmodule' is not beside it. Copy it next to the assembly.");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>
    /// An assembly of two modules whose dependency is missing cannot be answered from the metadata of its manifest module, which
    /// does not hold the types of the other module: it is a usage error that says so.
    /// </summary>
    [Fact]
    public async Task A_missing_dependency_of_an_assembly_of_modules_is_a_usage_error()
    {
        var folder = Directory.CreateTempSubdirectory("xrmd-cli-modules-").FullName;
        try
        {
            var (manifest, module) = CraftedAssembly.TwoModules("Second.netmodule", firstOfMissingBase: true);
            var path = Path.Combine(folder, "Crafted.dll");
            await File.WriteAllBytesAsync(path, manifest);
            await File.WriteAllBytesAsync(Path.Combine(folder, "Second.netmodule"), module);

            var act = () => AssemblyInspector.Inspect(path, withSdk: true);

            var error = act.Should().Throw<CliException>().Which;
            error.ExitCode.Should().Be(ExitCodes.Usage);
            error.Message.Should().StartWith($"'{path}' cannot be read: an assembly its modules depend on is not beside it. Copy its dependencies next to it.")
                .And.Contain("Xrmd.TestMissingDependency");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>The time a read of a crafted assembly of about 1 MB may take (the server's tests use the same).</summary>
    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(5);

    /// <summary>The memory a read of a crafted assembly of about 1 MB may allocate (the server's tests use the same).</summary>
    private const long MaxAllocated = 64L << 20;

    /// <summary>
    /// Inspects <paramref name="content"/> from a file within <see cref="Promptly"/>, allocating less than
    /// <see cref="MaxAllocated"/>, then from its metadata alone, which reads the same.
    /// </summary>
    private static async Task<InspectedAssembly> InspectMeasuredAsync(byte[] content, bool withSdk)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(path, content);
        try
        {
            var (inspected, allocated) = await Task.Run(() =>
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var inspected = AssemblyInspector.Inspect(path, withSdk);
                return (inspected, GC.GetAllocatedBytesForCurrentThread() - before);
            }).WaitAsync(Promptly);
            allocated.Should().BeLessThan(MaxAllocated);
            var byMetadata = await Task.Run(() => AssemblyInspector.InspectByMetadata(path)).WaitAsync(Promptly);
            byMetadata.IsNative.Should().Be(inspected.IsNative);
            byMetadata.PluginTypes.Should().HaveCount(inspected.PluginTypes.Count);
            byMetadata.PluginTypes.Zip(inspected.PluginTypes).All(p => string.Equals(p.First, p.Second, StringComparison.Ordinal))
                .Should().BeTrue();
            return inspected;
        }
        finally { File.Delete(path); }
    }

    /// <summary>Inspects <paramref name="content"/> from a file, both ways, within 10 seconds; the metadata read is the one asserted.</summary>
    private static async Task<InspectedAssembly> InspectPromptlyAsync(byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(path, content);
        try
        {
            var inspected = await Task.Run(() => AssemblyInspector.Inspect(path, withSdk: true)).WaitAsync(TimeSpan.FromSeconds(10));
            var byMetadata = await Task.Run(() => AssemblyInspector.InspectByMetadata(path)).WaitAsync(TimeSpan.FromSeconds(10));
            byMetadata.Should().BeEquivalentTo(inspected);
            return byMetadata;
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// Runs <c>xrmd plugin register</c> on <paramref name="content"/> in a child process (a server that never answers: the file
    /// is read first), with a home folder of its own; the exit code (-1 when it did not end within a minute) and the output.
    /// </summary>
    private static async Task<(int ExitCode, string Output)> RegisterInChildProcessAsync(byte[] content)
    {
        var folder = Directory.CreateTempSubdirectory("xrmd-cli-child-").FullName;
        try
        {
            var path = Path.Combine(folder, "Crafted.dll");
            await File.WriteAllBytesAsync(path, content);
            var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";
            var info = new System.Diagnostics.ProcessStartInfo(dotnet)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = folder,
            };
            info.Environment["HOME"] = folder;
            info.Environment["USERPROFILE"] = folder;
            info.Environment["XRMD_CONFIG_DIR"] = folder;
            foreach (var argument in new[] { Path.Combine(AppContext.BaseDirectory, "xrmd.dll"), "plugin", "register", path, "--url", "http://127.0.0.1:1" })
                info.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(info)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                return (-1, "timed out: " + await stderr);
            }

            return (process.ExitCode, await stdout + await stderr);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static async Task InspectRefusedAsync(byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        await File.WriteAllBytesAsync(path, content);
        try
        {
            foreach (var inspect in new Func<InspectedAssembly>[] { () => AssemblyInspector.Inspect(path, withSdk: true), () => AssemblyInspector.InspectByMetadata(path) })
            {
                var act = () => Task.Run(inspect).WaitAsync(TimeSpan.FromSeconds(10));
                (await act.Should().ThrowAsync<CliException>()).Which.ExitCode.Should().Be(ExitCodes.Usage);
            }
        }
        finally { File.Delete(path); }
    }
}
