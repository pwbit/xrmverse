using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using FluentAssertions;
using Xrmd.Pipeline.Native;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Sandbox;

namespace Xrmd.Pipeline.Tests;

/// <summary>
/// The names that the native reader, the core-name read of the SDK side and the reference check of a native assembly read are
/// charged to the budget they are given (S.4b, Decision 9): compiled assemblies take a small part of it, and none is read without it.
/// </summary>
public sealed class NameBudgetTests
{
    private static readonly string[] Assemblies =
    [
        "Xrmd.TestPlugins", "Xrmd.TestPlugins.EarlyBound", "Xrmd.TestWorkflowActivities", "Xrmd.TestPlugins.Native",
        "Xrmd.TestPlugins.NativeSdk", "Xrmd.Pipeline", "Xrmd.Plugins",
    ];

    /// <summary>The three reads, each with the names it charges.</summary>
    private static readonly (string Name, Action<MetadataReader, AssemblyTypeWalk.TypeNames> Read)[] Reads =
    [
        ("NativeAssemblyReader.ReadAssembly", (reader, names) => NativeAssemblyReader.ReadAssembly(reader, names)),
        ("PluginAssemblyLoader.CoreAssemblyName", (reader, names) => PluginAssemblyLoader.CoreAssemblyName(reader, names)),
        ("NativeAwareInspector.NativeMissingReferences", (reader, names) => NativeAwareInspector.NativeMissingReferences(reader, names)),
    ];

    public static TheoryData<string> AssemblyNames() => [.. Assemblies];

    /// <summary>Each read of a compiled assembly takes less than a fifth of the budget of its metadata.</summary>
    [Theory]
    [MemberData(nameof(AssemblyNames))]
    public void Compiled_assemblies_are_read_within_a_fifth_of_the_budget(string assembly)
    {
        using var pe = new PEReader(new MemoryStream(SdkInspectorAnswersTests.BytesOf(assembly), writable: false));
        var reader = pe.GetMetadataReader();

        foreach (var (name, read) in Reads)
        {
            var act = () => read(reader, new AssemblyTypeWalk.TypeNames(reader, AssemblyTypeWalk.DefaultBudget(reader) / 5));
            act.Should().NotThrow(name);
        }
    }

    /// <summary>Each read charges the names it is given: with a budget of one unit, it is refused as unreadable.</summary>
    [Theory]
    [MemberData(nameof(AssemblyNames))]
    public void No_read_takes_place_without_the_budget(string assembly)
    {
        using var pe = new PEReader(new MemoryStream(SdkInspectorAnswersTests.BytesOf(assembly), writable: false));
        var reader = pe.GetMetadataReader();

        foreach (var (name, read) in Reads)
        {
            var act = () => read(reader, new AssemblyTypeWalk.TypeNames(reader, 1));
            act.Should().Throw<BadImageFormatException>(name);
        }
    }
}
