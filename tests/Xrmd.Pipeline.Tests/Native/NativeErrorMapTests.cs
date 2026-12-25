using FluentAssertions;
using Xrmd.Core.Errors;
using Xrmd.Pipeline.Native;
using Xrmd.Plugins;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>The faults of a native plug-in's failures (S.4a, Decision 10).</summary>
public sealed class NativeErrorMapTests
{
    private const string TypeName = "Xrmd.TestPlugins.Native.Crashes";

    [Fact]
    public void Plugin_exception_without_a_code_is_400_isv_aborted()
    {
        var failure = NativeErrorMap.Map(new PluginException("refused: no"), TypeName);

        failure.Fault.ErrorCode.Should().Be(ErrorCodes.ISVAborted);
        failure.Fault.ErrorCode.Should().Be(unchecked((int)0x80040265));
        failure.Fault.HttpStatus.Should().Be(400);
        failure.Fault.Message.Should().Be("refused: no");
        failure.Unexpected.Should().BeFalse();
        failure.Detail.Should().Contain("refused: no");
    }

    [Fact]
    public void Plugin_exception_with_a_code_keeps_it()
    {
        var failure = NativeErrorMap.Map(new PluginException("bad input", unchecked((int)0x80040203)), TypeName);

        failure.Fault.ErrorCode.Should().Be(unchecked((int)0x80040203));
        failure.Fault.HttpStatus.Should().Be(400);
        failure.Fault.Message.Should().Be("bad input");
        failure.Unexpected.Should().BeFalse();
    }

    [Fact]
    public void Record_service_exception_is_400_with_its_code()
    {
        var failure = NativeErrorMap.Map(new RecordServiceException(ErrorCodes.ObjectDoesNotExist, "account With Id = 1 Does Not Exist"), TypeName);

        failure.Fault.ErrorCode.Should().Be(ErrorCodes.ObjectDoesNotExist);
        failure.Fault.HttpStatus.Should().Be(400);
        failure.Fault.Message.Should().Be("account With Id = 1 Does Not Exist");
        failure.Unexpected.Should().BeFalse();
    }

    [Fact]
    public void Other_exception_is_an_unexpected_500()
    {
        var failure = NativeErrorMap.Map(new InvalidOperationException("native crash"), TypeName);

        failure.Fault.ErrorCode.Should().Be(ErrorCodes.UnexpectedPluginException);
        failure.Fault.ErrorCode.Should().Be(unchecked((int)0x80040224));
        failure.Fault.HttpStatus.Should().Be(500);
        failure.Fault.Message.Should().Be(
            "Unexpected exception from plug-in (ExecuteAsync): Xrmd.TestPlugins.Native.Crashes: System.InvalidOperationException: native crash");
        failure.Unexpected.Should().BeTrue();
        failure.Detail.Should().StartWith("System.InvalidOperationException: native crash");
    }

    [Fact]
    public void Timeout_is_the_sdk_hosts_fault()
    {
        var failure = NativeErrorMap.Timeout();

        failure.Fault.ErrorCode.Should().Be(ErrorCodes.UnexpectedPluginException);
        failure.Fault.HttpStatus.Should().Be(500);
        failure.Fault.Message.Should().Be("The plug-in execution failed because the operation has timed-out at the Sandbox Host.");
        failure.Unexpected.Should().BeTrue();
    }
}
