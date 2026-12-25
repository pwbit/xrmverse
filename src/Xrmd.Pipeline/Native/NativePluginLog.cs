using Xrmd.Pipeline.Tracing;
using Xrmd.Plugins;

namespace Xrmd.Pipeline.Native;

/// <summary>
/// The log of one native plug-in run (S.4a, Decision 10): its lines joined with <c>\n</c>, truncated to
/// <see cref="PluginTraceWriter.MaxLength"/> as the trace of an SDK plug-in is. Thread-safe.
/// </summary>
internal sealed class NativePluginLog : IPluginLog
{
    private readonly System.Text.StringBuilder _text = new();
    private readonly object _gate = new();

    /// <summary>The lines written so far, separated by <c>\n</c>.</summary>
    public string Text
    {
        get { lock (_gate) return _text.ToString(); }
    }

    /// <inheritdoc />
    public void Write(string message)
    {
        lock (_gate)
        {
            if (_text.Length >= PluginTraceWriter.MaxLength) return;
            if (_text.Length > 0) _text.Append('\n');
            _text.Append(message);
            if (_text.Length > PluginTraceWriter.MaxLength) _text.Length = PluginTraceWriter.MaxLength;
        }
    }
}
