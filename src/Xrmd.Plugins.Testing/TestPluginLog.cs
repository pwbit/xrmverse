namespace Xrmd.Plugins.Testing;

/// <summary>A plug-in's trace log that keeps its lines for a test to read. Safe to write from several threads.</summary>
public sealed class TestPluginLog : IPluginLog
{
    private readonly List<string> lines = [];

    /// <summary>The lines written so far, in the order they were written.</summary>
    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (lines) return lines.ToArray();
        }
    }

    /// <inheritdoc />
    public void Write(string message)
    {
        lock (lines) lines.Add(message);
    }
}
