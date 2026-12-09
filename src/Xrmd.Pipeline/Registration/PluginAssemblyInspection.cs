using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;

namespace Xrmd.Pipeline.Registration;

/// <summary>
/// The plug-in type check of <see cref="RegistrationValidator"/> (S.2g1, Decision 2): what the registration of a <c>plugintype</c> asks
/// of an assembly, without naming the class that loads it. In an organization on the Microsoft SDK the answer comes from the loader;
/// in one on the xrmverse SDK the check is refused (<see cref="SdkFreePluginAssemblyInspector"/>).
/// </summary>
public interface IPluginAssemblyInspector
{
    /// <summary>The base type of a custom workflow activity (S.2g1, Decision 2), matched by full name.</summary>
    const string CodeActivityTypeName = "System.Activities.CodeActivity";

    /// <summary>Whether <paramref name="typeName"/> is a concrete type of the assembly that implements the SDK's plug-in interface.</summary>
    bool IsPluginType(byte[] content, string typeName);

    /// <summary>Whether <paramref name="typeName"/> is a custom workflow activity, read from the metadata only.</summary>
    bool IsWorkflowActivityType(byte[] content, string typeName);
}

/// <summary>
/// The inspector of an organization on the xrmverse SDK (S.2g1, Decision 2): it loads no Microsoft assembly, so both questions are
/// refused with the content check's own fault.
/// </summary>
public sealed class SdkFreePluginAssemblyInspector : IPluginAssemblyInspector
{
    /// <inheritdoc />
    public bool IsPluginType(byte[] content, string typeName) => throw Refusal();

    /// <inheritdoc />
    public bool IsWorkflowActivityType(byte[] content, string typeName) => throw Refusal();

    private static XrmdFaultException Refusal() => new(ErrorCodes.FeatureNotAvailable, SdkFreeMessages.PluginAssembly, 400);
}
