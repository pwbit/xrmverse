using Xrmd.Core.Errors;

namespace Xrmd.Pipeline.Sandbox;

/// <summary>A plug-in failure already mapped to a Dataverse fault; <see cref="Unexpected"/> failures must be trace-logged.</summary>
/// <remarks>It holds no exception object coming from the plug-in (whose type may live in the plug-in's collectible
/// load context): <see cref="Detail"/> keeps its full text instead.</remarks>
public sealed class PluginExecutionException(XrmdFaultException fault, bool unexpected, string? detail = null)
    : Exception(fault.Message, fault)
{
    /// <summary>The full text of the plug-in's exception (type, message, stack, inner exceptions), for <c>plugintracelog.exceptiondetails</c>.</summary>
    public string? Detail { get; } = detail;

    /// <summary>The mapped fault (code, message, HTTP status).</summary>
    public XrmdFaultException Fault { get; } = fault;

    /// <summary>True when the plug-in crashed or timed out (anything but an intentional abort); a trace-log row is then mandatory.</summary>
    public bool Unexpected { get; } = unexpected;

    /// <summary>
    /// The fault of an intentional abort (<c>InvalidPluginExecutionException</c> semantics): 400 with <paramref name="code"/>
    /// (ISVAborted by default) and <paramref name="message"/>. Also the fault of a real-time workflow's canceling stop and of a
    /// business rule's error (plan 2.14, rulings W11 and W15). On the model, so that callers outside the SDK plug-in adapter
    /// raise it without naming the plug-in runner (S.2i3a, Decision 5).
    /// </summary>
    public static XrmdFaultException Aborted(string message, int code = ErrorCodes.ISVAborted) => new(code, message, 400);
}
