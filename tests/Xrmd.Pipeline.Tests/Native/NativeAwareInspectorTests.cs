using FluentAssertions;
using Xrmd.Pipeline.Native;
using Xrmd.Pipeline.Registration;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>The inspector that answers for native assemblies and passes every other one on (S.4a, Decision 8).</summary>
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
