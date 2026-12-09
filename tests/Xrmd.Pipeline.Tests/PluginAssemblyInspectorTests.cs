using System.Reflection;
using FluentAssertions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Sandbox;

namespace Xrmd.Pipeline.Tests;

/// <summary>
/// The plug-in type check of <see cref="RegistrationValidator"/> behind <see cref="IPluginAssemblyInspector"/> (S.2g1, Decision 2): the
/// loader answers through it as it answers directly, the SDK-free implementation refuses, and the validator names no loader.
/// </summary>
[Collection(WorkflowActivityAssemblyCollection.Name)]
public class PluginAssemblyInspectorTests
{
    private static readonly string[] TypeNames =
    [
        "Xrmd.TestPlugins.ContextRecorderPlugin", "Xrmd.TestPlugins.DerivedPlugin", "Xrmd.TestPlugins.NotAPlugin", "Xrmd.TestPlugins.NoSuchType",
        "Xrmd.TestWorkflowActivities.CreateTaskActivity", "Xrmd.TestWorkflowActivities.DerivedActivity",
        "Xrmd.TestWorkflowActivities.ActivityBase", "Xrmd.TestWorkflowActivities.NotAnActivity",
        "Xrmd.TestPlugins.EarlyBound.EarlyBoundLogPlugin", "Xrmd.TestPlugins.EarlyBound.Pipe", "",
    ];

    public static TheoryData<int> Contents() => [0, 1, 2, 3];

    private static byte[] ContentOf(int index) => index switch
    {
        0 => TestPluginAssembly.Bytes,
        1 => TestPluginAssembly.EarlyBoundBytes,
        2 => TestPluginAssembly.WorkflowActivityBytes,
        _ => [1, 2, 3],
    };

    [Theory]
    [MemberData(nameof(Contents))]
    public void Inspector_answers_as_the_loader(int content)
    {
        var loader = new PluginAssemblyLoader();
        var inspector = (IPluginAssemblyInspector)loader;
        var bytes = ContentOf(content);
        foreach (var name in TypeNames)
        {
            inspector.IsPluginType(bytes, name).Should().Be(loader.IsPluginType(bytes, name), name);
            inspector.IsWorkflowActivityType(bytes, name).Should().Be(PluginAssemblyLoader.IsWorkflowActivityType(bytes, name), name);
        }
    }

    [Theory]
    [MemberData(nameof(Contents))]
    public void Sdk_free_inspector_refuses(int content)
    {
        IPluginAssemblyInspector inspector = new SdkFreePluginAssemblyInspector();
        var bytes = ContentOf(content);
        foreach (var act in new Action[] { () => inspector.IsPluginType(bytes, TypeNames[0]), () => inspector.IsWorkflowActivityType(bytes, TypeNames[4]) })
        {
            var fault = act.Should().Throw<XrmdFaultException>().Which;
            fault.ErrorCode.Should().Be(ErrorCodes.FeatureNotAvailable);
            fault.HttpStatus.Should().Be(400);
            fault.Message.Should().Be(SdkFreeMessages.PluginAssembly);
        }
    }

    [Fact]
    public void Code_activity_name_is_todays()
    {
        IPluginAssemblyInspector.CodeActivityTypeName.Should().Be(PluginAssemblyLoader.CodeActivityTypeName);
        IPluginAssemblyInspector.CodeActivityTypeName.Should().Be("System.Activities.CodeActivity");
    }

    [Fact]
    public void Validator_names_no_loader()
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var type = typeof(RegistrationValidator);
        var constructors = type.GetConstructors(All);
        constructors.SelectMany(c => c.GetParameters()).Select(p => p.ParameterType).Should().NotContain(typeof(PluginAssemblyLoader));
        constructors.SelectMany(c => c.GetParameters()).Select(p => p.ParameterType).Should().Contain(typeof(IPluginAssemblyInspector));
        type.GetFields(All).Select(f => f.FieldType).Should().NotContain(typeof(PluginAssemblyLoader));
        type.GetProperties(All).Select(p => p.PropertyType).Should().NotContain(typeof(PluginAssemblyLoader));
    }
}
