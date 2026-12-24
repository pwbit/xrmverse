using System.Runtime.CompilerServices;

namespace Xrmd.Abstractions.Sdk;

/// <summary>
/// The hook through which <c>SdkMirror</c> gives the SDK form of a model metadata value (S.2e3c3b2b2, Decision 3): the converter
/// the SDK adapters' module (where the bridge is since S.2i3c5, Decision 5) installs from its module initializer, and its suspension
/// (a test seam). This class names no SDK type and holds only BCL statics, so the module initializer of the SDK adapters' module can
/// install the converter without running <c>SdkMirror</c>'s static constructor (which loads the Microsoft SDK): loading the bridge's
/// module never requires the SDK.
/// </summary>
internal static class MetadataTwins
{
    /// <summary>The installed converter of the model metadata values (see <see cref="Install"/>), or null.</summary>
    private static Func<object, object>? _converter;

    /// <summary>True while the converter is suspended in this flow (<see cref="Suspend"/>, a test seam).</summary>
    private static readonly AsyncLocal<bool> Suspended = new();

    /// <summary>
    /// The assembly-qualified name of the type whose module installs the converter (<c>SdkMetadataBridge</c>); a test pins it to
    /// that type, so a rename fails there.
    /// </summary>
    internal const string Installer = "Xrmd.Metadata.SdkMetadataBridge, Xrmd.Sdk.Adapters";

    /// <summary>
    /// Installs the converter that gives the SDK form of a model metadata value (see the remarks of <c>SdkMirror</c>); the SDK
    /// adapters' module (where the bridge is since S.2i3c5, Decision 5) installs it from its module initializer. Installing the same
    /// delegate again does nothing.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another converter is already installed.</exception>
    internal static void Install(Func<object, object> toSdk)
    {
        ArgumentNullException.ThrowIfNull(toSdk);
        var existing = Interlocked.CompareExchange(ref _converter, toSdk, null);
        if (existing is not null && !Equals(existing, toSdk))
            throw new InvalidOperationException("Another metadata converter is already installed in the mirror.");
    }

    /// <summary>Test seam: suspends the converter in this flow until the result is disposed.</summary>
    internal static IDisposable Suspend()
    {
        var previous = Suspended.Value;
        Suspended.Value = true;
        return new Suspension(previous);
    }

    private sealed class Suspension(bool previous) : IDisposable
    {
        public void Dispose() => Suspended.Value = previous;
    }

    /// <summary>
    /// The installed converter, or null when it is suspended or none is installed. When none is installed yet, the SDK adapters'
    /// module (where the bridge is since S.2i3c5, Decision 5) is initialized first: its initializer installs the converter, and a
    /// module initializer runs only when its module is first touched, which a model definition built without that module's code would
    /// not do.
    /// </summary>
    internal static Func<object, object>? Converter()
    {
        if (Suspended.Value) return null;
        if (Volatile.Read(ref _converter) is { } installed) return installed;
        if (Type.GetType(Installer, throwOnError: false) is { } installer)
            RuntimeHelpers.RunModuleConstructor(installer.Module.ModuleHandle);
        return Volatile.Read(ref _converter);
    }
}
