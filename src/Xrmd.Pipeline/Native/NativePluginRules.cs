using Xrmd.Plugins;

namespace Xrmd.Pipeline.Native;

/// <summary>
/// The registration rules of a native plug-in assembly and its types (S.4a, Decision 7): each text is one sentence, which the
/// registration answers with 400 <c>InvalidArgument</c>.
/// </summary>
public static class NativePluginRules
{
    /// <summary>The answer to a native type sent with <c>isworkflowactivity</c> true.</summary>
    public const string NoWorkflowActivity = "A native plug-in assembly has no custom workflow activities.";

    /// <summary>The version of <c>Xrmd.Plugins</c> this server runs: plug-ins built against the same major are accepted.</summary>
    public static Version HostVersion => typeof(IXrmPlugin).Assembly.GetName().Version!;

    /// <summary>
    /// Why the native assembly <paramref name="info"/> cannot be registered on a server whose <c>Xrmd.Plugins</c> is
    /// <paramref name="host"/>; null when it can.
    /// </summary>
    public static string? AssemblyProblem(NativeAssemblyInfo info, Version host)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(host);
        if (info.MicrosoftSdkReferences.Count > 0)
            return $"The assembly '{info.Name}' references Xrmd.Plugins and the Microsoft SDK ({string.Join(", ", info.MicrosoftSdkReferences)}): "
                   + "a plug-in assembly is built on one of them only.";
        if (info.PluginsVersion is { } version && version.Major != host.Major)
            return $"The assembly '{info.Name}' is built against Xrmd.Plugins {version}; this server accepts plug-ins built against Xrmd.Plugins {host.Major}.x.";
        return null;
    }

    /// <summary>Why <paramref name="typeName"/> of the native assembly <paramref name="info"/> is not a plug-in type; null when it is.</summary>
    public static string? TypeProblem(NativeAssemblyInfo info, string typeName)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(typeName);
        if (info.TypesWithoutConstructor.Contains(typeName, StringComparer.Ordinal))
            return $"Plug-in type '{typeName}' in assembly '{info.Name}' has no public parameterless constructor: "
                   + "a native plug-in reads its configuration from PluginContext.Configuration.";
        if (!info.PluginTypes.Contains(typeName, StringComparer.Ordinal))
            return $"Plug-in type '{typeName}' was not found in assembly '{info.Name}' or does not implement Xrmd.Plugins.IXrmPlugin.";
        return null;
    }
}
