using System.Reflection;
using System.Runtime.Loader;
using FluentAssertions;
using Xrmd.Pipeline.Native;
using Xrmd.Pipeline.Registration;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>
/// The inspector that answers for native assemblies and passes every other one on (S.4a, Decision 8). In the collection that runs
/// alone, so the default load context's assemblies change only with what a test does.
/// </summary>
[Collection("default-context-dependency")]
public sealed class NativeAwareInspectorTests
{
    private const string Ns = "Xrmd.TestPlugins.Native.";

    [Fact]
    public void Native_content_is_answered_without_the_inner_inspector()
    {
        var inspector = new NativeAwareInspector(new ThrowingInspector());
        var bytes = NativeAssemblyReaderTests.NativeBytes;

        inspector.IsPluginType(bytes, Ns + "StampDescription").Should().BeTrue();
        inspector.IsPluginType(bytes, Ns + "Derived").Should().BeTrue();
        inspector.IsPluginType(bytes, Ns + "NotAPlugin").Should().BeFalse();
        inspector.IsPluginType(bytes, Ns + "NoConstructor").Should().BeFalse();
        inspector.IsWorkflowActivityType(bytes, Ns + "StampDescription").Should().BeFalse();
        inspector.MissingReferences(bytes).Should().BeEmpty();
        inspector.SdkSide.Should().BeOfType<ThrowingInspector>();
    }

    [Fact]
    public void Other_content_goes_to_the_inner_inspector()
    {
        var inner = new RecordingInspector();
        var inspector = new NativeAwareInspector(inner);
        byte[][] contents = [TestPluginAssembly.Bytes, [1, 2, 3]];

        foreach (var bytes in contents)
        {
            inspector.IsPluginType(bytes, "A").Should().BeTrue();
            inspector.IsWorkflowActivityType(bytes, "B").Should().BeTrue();
            inspector.MissingReferences(bytes).Should().Equal("inner");
        }

        inner.Calls.Should().Equal("IsPluginType A", "IsWorkflowActivityType B", "MissingReferences",
            "IsPluginType A", "IsWorkflowActivityType B", "MissingReferences");
    }

    [Fact]
    public void Missing_references_load_nothing()
    {
        var crafted = new CraftedAssembly();
        crafted.AddClass("Plugin", implements: true, constructor: true);
        crafted.AddReference("Microsoft.Xrm.Sdk");
        crafted.AddReference("Xrmd.TestMissingDependency");
        var bytes = crafted.ToBytes();
        var inspector = new NativeAwareInspector(new ThrowingInspector());
        // Other tests of the process may have loaded the SDK already: the call must add no copy of it.
        static int SdkCopies() => AssemblyLoadContext.Default.Assemblies.Count(a => a.GetName().Name == "Microsoft.Xrm.Sdk");
        var before = AssemblyLoadContext.Default.Assemblies.Count();
        var sdkBefore = SdkCopies();
        var asked = new List<string>();
        Assembly? Resolving(AssemblyLoadContext context, AssemblyName name)
        {
            lock (asked) asked.Add(name.Name!);
            return null;
        }

        AssemblyLoadContext.Default.Resolving += Resolving;
        IReadOnlyList<string> missing;
        try
        {
            missing = inspector.MissingReferences(bytes);
        }
        finally
        {
            AssemblyLoadContext.Default.Resolving -= Resolving;
        }

        missing.Should().Equal("Microsoft.Xrm.Sdk", "Xrmd.TestMissingDependency");
        AssemblyLoadContext.Default.Assemblies.Count().Should().Be(before);
        SdkCopies().Should().Be(sdkBefore);
        lock (asked) asked.Should().NotContain(["Microsoft.Xrm.Sdk", "Xrmd.TestMissingDependency"]);
    }

    /// <summary>
    /// 30 000 assembly references that share one name of 400 000 characters: each is listed as missing, and the shared name is
    /// read and looked up once.
    /// </summary>
    [Fact]
    public async Task Missing_references_sharing_one_long_name_are_listed_promptly()
    {
        var content = CraftedAssembly.ReferencesSharingOneLongName(30_000, 400_000);
        var name = new string('r', 400_000);
        var inspector = new NativeAwareInspector(new ThrowingInspector());

        var (missing, allocated) = await Task.Run(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var missing = inspector.MissingReferences(content);
            return (missing, GC.GetAllocatedBytesForCurrentThread() - before);
        }).WaitAsync(AssemblyTypeWalkTests.Promptly);

        missing.Should().HaveCount(30_000);
        missing.All(n => string.Equals(n, name, StringComparison.Ordinal)).Should().BeTrue();
        allocated.Should().BeLessThan(AssemblyTypeWalkTests.MaxAllocated);
    }

    private sealed class ThrowingInspector : IPluginAssemblyInspector
    {
        public bool IsPluginType(byte[] content, string typeName) => throw new InvalidOperationException("inner");
        public bool IsWorkflowActivityType(byte[] content, string typeName) => throw new InvalidOperationException("inner");
        public IReadOnlyList<string> MissingReferences(byte[] content) => throw new InvalidOperationException("inner");
    }

    private sealed class RecordingInspector : IPluginAssemblyInspector
    {
        public List<string> Calls { get; } = [];

        public bool IsPluginType(byte[] content, string typeName)
        {
            Calls.Add("IsPluginType " + typeName);
            return true;
        }

        public bool IsWorkflowActivityType(byte[] content, string typeName)
        {
            Calls.Add("IsWorkflowActivityType " + typeName);
            return true;
        }

        public IReadOnlyList<string> MissingReferences(byte[] content)
        {
            Calls.Add("MissingReferences");
            return ["inner"];
        }
    }
}
