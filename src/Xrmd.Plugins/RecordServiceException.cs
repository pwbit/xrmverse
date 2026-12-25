namespace Xrmd.Plugins;

/// <summary>Thrown by <see cref="IRecordService"/> when the server refuses a call; carries the server's error code and message.</summary>
public sealed class RecordServiceException : Exception
{
    /// <summary>Creates the exception for a refused call.</summary>
    /// <param name="errorCode">The server's error code.</param>
    /// <param name="message">The server's message.</param>
    public RecordServiceException(int errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    /// <summary>The server's error code.</summary>
    public int ErrorCode { get; }
}
