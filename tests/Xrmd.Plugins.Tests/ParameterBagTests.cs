using FluentAssertions;
using Xrmd.Plugins;

namespace Xrmd.Plugins.Tests;

public sealed class ParameterBagTests
{
    [Fact]
    public void Keys_are_ordinal()
    {
        var bag = new ParameterBag { ["Target"] = 1, ["target"] = 2 };

        bag.Should().HaveCount(2);
        bag["Target"].Should().Be(1);
        bag["target"].Should().Be(2);
        bag.ContainsKey("TARGET").Should().BeFalse();
        bag.Comparer.Should().BeSameAs(StringComparer.Ordinal);
    }
}
