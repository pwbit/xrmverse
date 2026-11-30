using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Solution;

/// <summary>
/// The SDK twins of <see cref="ExportedSettings"/> (S.2e3c3b2b1): the model body on the model of the argument, its result bridged
/// back to a fresh SDK object (the caller owns it). Transitional: removed with the SDK view (S.2i).
/// </summary>
public static partial class ExportedSettings
{
    /// <summary>The SDK twin of <see cref="Entity(IMetadataStore, TableDefinition, bool)"/>.</summary>
    /// <param name="attributes">Fill the copy's attributes too; false leaves the copy without attributes.</param>
    /// <exception cref="XrmdFaultException">500 Unexpected for a kept setting that cannot be shown on its property (never dropped silently).</exception>
    /// <remarks>The bridge sets the properties a kept empty element made null back to null (<see cref="EmptiedSettings"/>).</remarks>
    public static EntityMetadata Entity(IMetadataStore store, EntityMetadata entity, bool attributes = true)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(entity);
        return SdkMetadataBridge.ToSdk(Entity(store, SdkTwin.Model(entity), attributes));
    }

    /// <summary>The SDK twin of <see cref="Attribute(IMetadataStore, string, ColumnDefinition)"/>.</summary>
    /// <exception cref="XrmdFaultException">500 Unexpected for a kept setting that cannot be shown on its property.</exception>
    /// <remarks>The bridge sets the properties a kept empty element made null back to null (<see cref="EmptiedSettings"/>).</remarks>
    public static AttributeMetadata Attribute(IMetadataStore store, string entity, AttributeMetadata attribute)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(attribute);
        return SdkMetadataBridge.ToSdk(Attribute(store, entity, SdkTwin.Model(attribute)));
    }

    /// <summary>The SDK twin of <see cref="AttributeDefaults(ColumnDefinition)"/>.</summary>
    internal static IReadOnlyDictionary<string, string> AttributeDefaults(AttributeMetadata attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        // Bridges the whole column (SdkTwin.Model) to learn its model type: a cost paid on CreateEntity/CreateAttribute/CreateOneToMany validation, acceptable until S.2i.
        return AttributeDefaults(SdkTwin.Model(attribute));
    }
}
