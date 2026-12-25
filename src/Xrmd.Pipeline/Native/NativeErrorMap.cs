using Xrmd.Core.Errors;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Plugins;

namespace Xrmd.Pipeline.Native;

/// <summary>The faults of a native plug-in's failures (S.4a, Decision 10), as the SDK plug-in host maps its plug-ins'.</summary>
public static class NativeErrorMap
{
    /// <summary>The text of the timeout fault: today's text of the SDK plug-in host.</summary>
    public const string TimeoutMessage = "The plug-in execution failed because the operation has timed-out at the Sandbox Host.";

    /// <summary>
    /// Maps an exception thrown by plug-in code: <see cref="PluginException"/> → 400 with its message and its code
    /// (<see cref="ErrorCodes.ISVAborted"/> when it has none) and <see cref="RecordServiceException"/> → 400 with its code and
    /// message, both expected; anything else → unexpected 500 <see cref="ErrorCodes.UnexpectedPluginException"/>. The full text of
    /// the exception is the failure's detail.
    /// </summary>
    public static PluginExecutionException Map(Exception ex, string typeName)
    {
        ArgumentNullException.ThrowIfNull(ex);
        var detail = ex.ToString();
        return ex switch
        {
            PluginException plugin => new PluginExecutionException(
                PluginExecutionException.Aborted(plugin.Message, plugin.ErrorCode ?? ErrorCodes.ISVAborted), false, detail),
            RecordServiceException service => new PluginExecutionException(
                new XrmdFaultException(service.ErrorCode, service.Message, 400), false, detail),
            _ => new PluginExecutionException(new XrmdFaultException(ErrorCodes.UnexpectedPluginException,
                $"Unexpected exception from plug-in (ExecuteAsync): {typeName}: {ex.GetType().FullName}: {ex.Message}", 500), true, detail),
        };
    }

    /// <summary>The failure of a plug-in that ran past the timeout: unexpected 500 <see cref="ErrorCodes.UnexpectedPluginException"/>.</summary>
    public static PluginExecutionException Timeout() =>
        new(new XrmdFaultException(ErrorCodes.UnexpectedPluginException, TimeoutMessage, 500), true);
}
