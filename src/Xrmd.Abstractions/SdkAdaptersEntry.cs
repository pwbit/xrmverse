using Microsoft.Extensions.DependencyInjection;

namespace Xrmd.Abstractions;

/// <summary>
/// The Microsoft SDK adapters (S.2i3c1, Decision 2): the part of the host that an organization on the Microsoft SDK needs. The
/// host does not reference their assembly: it loads it by path from its own folder and calls its entry.
/// </summary>
public interface ISdkAdapters
{
    /// <summary>Registers the services of an organization on the Microsoft SDK.</summary>
    void AddServices(IServiceCollection services);

    /// <summary>The SDK's start-up work, before any database work.</summary>
    void Start();
}

/// <summary>Names the adapters' <see cref="ISdkAdapters"/> type (S.2i3c1, Decision 2).</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class SdkAdaptersEntryAttribute(Type entry) : Attribute
{
    /// <summary>The adapters' <see cref="ISdkAdapters"/> type, made with its public parameterless constructor.</summary>
    public Type Entry { get; } = entry;
}
