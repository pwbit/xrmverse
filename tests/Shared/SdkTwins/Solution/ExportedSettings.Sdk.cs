using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Solution;

/// <summary>
/// The test copies of the SDK twins of <see cref="ExportedSettings"/> (S.2i2a, Decision 4): the model body on the model of the
/// argument (<see cref="SdkMetadataView.ToModel(EntityMetadata)"/>), its result bridged back to a fresh SDK object (the caller owns it).
/// </summary>
internal static class SdkExportedSettings
{
    /// <summary>The SDK twin of <see cref="ExportedSettings.Entity(IMetadataStore, TableDefinition, bool)"/>.</summary>
    /// <param name="attributes">Fill the copy's attributes too; false leaves the copy without attributes.</param>
    /// <exception cref="XrmdFaultException">500 Unexpected for a kept setting that cannot be shown on its property (never dropped silently).</exception>
    /// <remarks>The bridge sets the properties a kept empty element made null back to null (<see cref="EmptiedSettings"/>).</remarks>
    public static EntityMetadata Entity(IMetadataStore store, EntityMetadata entity, bool attributes = true)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(entity);
        return SdkMetadataBridge.ToSdk(ExportedSettings.Entity(store, entity.ToModel(), attributes));
    }

    /// <summary>The SDK twin of <see cref="ExportedSettings.Attribute(IMetadataStore, string, ColumnDefinition)"/>.</summary>
    /// <exception cref="XrmdFaultException">500 Unexpected for a kept setting that cannot be shown on its property.</exception>
    /// <remarks>The bridge sets the properties a kept empty element made null back to null (<see cref="EmptiedSettings"/>).</remarks>
    public static AttributeMetadata Attribute(IMetadataStore store, string entity, AttributeMetadata attribute)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(attribute);
        return SdkMetadataBridge.ToSdk(ExportedSettings.Attribute(store, entity, attribute.ToModel()));
    }

    /// <summary>The SDK twin of <see cref="ExportedSettings.AttributeDefaults(ColumnDefinition)"/>.</summary>
    public static IReadOnlyDictionary<string, string> AttributeDefaults(AttributeMetadata attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        return ExportedSettings.AttributeDefaults(attribute.ToModel());
    }
}
