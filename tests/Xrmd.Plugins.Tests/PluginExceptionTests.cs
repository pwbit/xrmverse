using FluentAssertions;
using Xrmd.Plugins;

namespace Xrmd.Plugins.Tests;

public sealed class PluginExceptionTests
{
    [Fact]
    public void Error_code_is_null_unless_given()
    {
        new PluginException("Refused.").ErrorCode.Should().BeNull();
        var inner = new InvalidOperationException("inner");
        var wrapped = new PluginException("Refused.", inner);
        wrapped.ErrorCode.Should().BeNull();
        wrapped.InnerException.Should().BeSameAs(inner);
        wrapped.Message.Should().Be("Refused.");
    }

    [Fact]
    public void Error_code_is_kept()
    {
        var ex = new PluginException("Refused.", unchecked((int)0x80040265));

        ex.ErrorCode.Should().Be(unchecked((int)0x80040265));
        ex.Message.Should().Be("Refused.");
    }

    [Fact]
    public void Record_service_exception_keeps_its_code()
    {
        var ex = new RecordServiceException(unchecked((int)0x80040217), "Not found.");

        ex.ErrorCode.Should().Be(unchecked((int)0x80040217));
        ex.Message.Should().Be("Not found.");
    }
}
