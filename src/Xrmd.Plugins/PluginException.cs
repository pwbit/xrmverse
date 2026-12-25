namespace Xrmd.Plugins;

/// <summary>
/// Thrown by a plug-in to refuse the operation: the step fails, the transaction rolls back and the caller receives the message
/// as a client error, with <see cref="ErrorCode"/> when given.
/// </summary>
public class PluginException : Exception
{
    /// <summary>Refuses the operation with a message.</summary>
    /// <param name="message">The message the caller receives.</param>
    public PluginException(string message)
        : base(message)
    {
    }

    /// <summary>Refuses the operation with a message and an error code.</summary>
    /// <param name="message">The message the caller receives.</param>
    /// <param name="errorCode">The error code the caller receives.</param>
    public PluginException(string message, int errorCode)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    /// <summary>Refuses the operation with a message and the exception that caused the refusal.</summary>
    /// <param name="message">The message the caller receives.</param>
    /// <param name="inner">The exception that caused the refusal.</param>
    public PluginException(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>The error code the caller receives, or null for the server's code of a refusal by a plug-in.</summary>
    public int? ErrorCode { get; }
}
