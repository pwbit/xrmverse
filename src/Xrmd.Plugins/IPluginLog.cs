namespace Xrmd.Plugins;

/// <summary>The trace log of a step: its lines are kept with the step's run and returned with a failure.</summary>
public interface IPluginLog
{
    /// <summary>Adds a line to the log.</summary>
    /// <param name="message">The text of the line.</param>
    void Write(string message);
}
