namespace Xrmd.Plugins.Testing;

/// <summary>
/// The check the server makes of the values a native plug-in passes (S.4c, Decision 4): null, <see cref="string"/>,
/// <see cref="bool"/>, <see cref="int"/>, <see cref="long"/>, <see cref="double"/>, <see cref="decimal"/>, <see cref="Guid"/>,
/// <see cref="DateTime"/>, a byte array, <see cref="Money"/>, <see cref="Choice"/>, <see cref="ChoiceList"/>,
/// <see cref="RecordRef"/>, <see cref="RecordRefList"/>, <see cref="Record"/> (its columns too), <see cref="RecordList"/> and
/// <see cref="AliasedValue"/> (its value too) pass; any other value, or a value that contains itself, is refused with the
/// server's text.
/// </summary>
public static class PluginValues
{
    /// <summary>
    /// Checks the values of <see cref="PluginContext.Input"/> (the Target included), <see cref="PluginContext.Output"/> and
    /// <see cref="PluginContext.Shared"/>, as the server reads them back when a plug-in returns.
    /// </summary>
    /// <param name="context">The context the plug-in ran with.</param>
    /// <exception cref="PluginException">A value is refused; the text names the key, or the column that holds it.</exception>
    public static void Check(PluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        foreach (var bag in new[] { context.Input, context.Output, context.Shared })
            foreach (var (key, value) in bag)
                Check(key, value);
    }

    /// <summary>Checks one value, as the server checks the value of <paramref name="key"/>.</summary>
    /// <param name="key">The key or the column that holds the value.</param>
    /// <param name="value">The value.</param>
    /// <exception cref="PluginException">The value is refused; the text names <paramref name="key"/>, or the column that holds the
    /// refused value.</exception>
    public static void Check(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        Walk(value, key, new HashSet<object>(ReferenceEqualityComparer.Instance));
    }

    /// <summary>True when <paramref name="value"/> passes, without saying why it would not.</summary>
    internal static bool Passes(object? value)
    {
        try
        {
            Check("value", value);
            return true;
        }
        catch (PluginException)
        {
            return false;
        }
    }

    /// <summary>
    /// The server's walk: <paramref name="path"/> holds the lists, records and aliased values being checked, so that one that
    /// holds itself is refused rather than followed; a record's columns are checked under their own names.
    /// </summary>
    private static void Walk(object? value, string key, HashSet<object> path)
    {
        switch (value)
        {
            case null or string or bool or int or long or double or decimal or Guid or DateTime or byte[]:
            case Money or Choice or ChoiceList or RecordRef:
                return;
            case RecordRefList:
                Enter(value, key, path);
                path.Remove(value);
                return;
            case Record record:
                Enter(value, key, path);
                foreach (var (column, item) in record) Walk(item, column, path);
                path.Remove(value);
                return;
            case RecordList list:
                Enter(value, key, path);
                foreach (var item in list)
                    if (item is not null)
                        Walk(item, key, path);
                path.Remove(value);
                return;
            case AliasedValue aliased:
                Enter(value, key, path);
                Walk(aliased.Value, key, path);
                path.Remove(value);
                return;
            default:
                throw new PluginException(
                    $"The value of '{key}' has type {value.GetType().FullName}, which a native plug-in cannot pass; use one of the types of Xrmd.Plugins.");
        }
    }

    private static void Enter(object value, string key, HashSet<object> path)
    {
        if (!path.Add(value))
            throw new PluginException($"The value of '{key}' contains itself, which a native plug-in cannot pass.");
    }
}
