namespace Xrmd.Schema;

/// <summary>A schema YAML file that is not valid: the message names the problem and where it is (1-based line and column).</summary>
public class SchemaFormatException : Exception
{
    public SchemaFormatException(string message, long line, long column, Exception? inner = null)
        : base($"(line {line}, column {column}): {message}", inner)
    {
        Detail = message;
        Line = line;
        Column = column;
    }

    /// <summary>The message without the position.</summary>
    public string Detail { get; }

    public long Line { get; }

    public long Column { get; }
}
