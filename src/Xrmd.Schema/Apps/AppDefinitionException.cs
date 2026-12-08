namespace Xrmd.Schema.Apps;

/// <summary>An app definition file that is not valid: the message names the problem and where it is (1-based line and column).</summary>
public sealed class AppDefinitionException : SchemaFormatException
{
    public AppDefinitionException(string message, long line, long column, Exception? inner = null)
        : base(message, line, column, inner)
    {
    }
}
