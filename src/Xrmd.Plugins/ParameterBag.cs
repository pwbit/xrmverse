namespace Xrmd.Plugins;

/// <summary>Named parameters of a message. Names are compared ordinally: <c>Target</c> and <c>target</c> are two names.</summary>
public sealed class ParameterBag : Dictionary<string, object?>
{
    /// <summary>Creates an empty bag.</summary>
    public ParameterBag()
        : base(StringComparer.Ordinal)
    {
    }
}
