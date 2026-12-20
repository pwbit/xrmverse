using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;

namespace Xrmd.Pipeline.Registration;

/// <summary>
/// What the plug-in type check of <see cref="RegistrationValidator"/> (S.2g1, Decision 2) and the doctor's assembly check (S.2i3a,
/// Decision 6) ask of an assembly, without naming the class that loads it. In an organization on the Microsoft SDK the answer comes
/// from the loader; in one on the xrmverse SDK the check is refused (<see cref="SdkFreePluginAssemblyInspector"/>).
/// </summary>
public interface IPluginAssemblyInspector
{
    /// <summary>The base type of a custom workflow activity (S.2g1, Decision 2), matched by full name.</summary>
    const string CodeActivityTypeName = "System.Activities.CodeActivity";

    /// <summary>Whether <paramref name="typeName"/> is a concrete type of the assembly that implements the SDK's plug-in interface.</summary>
    bool IsPluginType(byte[] content, string typeName);

    /// <summary>Whether <paramref name="typeName"/> is a custom workflow activity, read from the metadata only.</summary>
    bool IsWorkflowActivityType(byte[] content, string typeName);

    /// <summary>
    /// The simple names of the references the content's assembly cannot resolve in a plug-in load context; empty when all resolve
    /// (S.2i3a, Decision 6: the doctor's assembly check).
    /// </summary>
    IReadOnlyList<string> MissingReferences(byte[] content);
}

/// <summary>
/// The inspector of an organization on the xrmverse SDK (S.2g1, Decision 2): it loads no Microsoft assembly, so every question is
/// refused with the content check's own fault.
/// </summary>
public sealed class SdkFreePluginAssemblyInspector : IPluginAssemblyInspector
{
    /// <inheritdoc />
    public bool IsPluginType(byte[] content, string typeName) => throw Refusal();

    /// <inheritdoc />
    public bool IsWorkflowActivityType(byte[] content, string typeName) => throw Refusal();

    /// <inheritdoc />
    public IReadOnlyList<string> MissingReferences(byte[] content) => throw Refusal();

    private static XrmdFaultException Refusal() => new(ErrorCodes.FeatureNotAvailable, SdkFreeMessages.PluginAssembly, 400);
}
