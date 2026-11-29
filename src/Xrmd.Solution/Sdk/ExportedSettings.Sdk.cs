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
    public static EntityMetadata Entity(IMetadataStore store, EntityMetadata entity, bool attributes = true)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(entity);
        var copy = SdkMetadataBridge.ToSdk(Entity(store, SdkTwin.Model(entity), attributes, out var nulled));
        RestoreNulls(copy, nulled);
        return copy;
    }

    /// <summary>The SDK twin of <see cref="Attribute(IMetadataStore, string, ColumnDefinition)"/>.</summary>
    /// <exception cref="XrmdFaultException">500 Unexpected for a kept setting that cannot be shown on its property.</exception>
    public static AttributeMetadata Attribute(IMetadataStore store, string entity, AttributeMetadata attribute)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(attribute);
        var copy = SdkMetadataBridge.ToSdk(Attribute(store, entity, SdkTwin.Model(attribute), out var nulled));
        RestoreNulls(copy, nulled);
        return copy;
    }

    /// <summary>
    /// Sets back to null, on the bridged copy, the properties a kept empty element made null on the model copy (S.2e3c3b2b1, Decision 2
    /// edge fix). The gap: <see cref="SdkMetadataBridge.ToSdk(ColumnDefinition)"/> writes no null, so the default the SDK
    /// constructor sets survives the bridge (<c>AttributeType</c> and <c>AttributeTypeName</c> of every concrete attribute type,
    /// <c>IsValidForCreate</c> and <c>IsValidForUpdate</c> of <see cref="FileAttributeMetadata"/>), where the read showed null. Only
    /// those properties: a stored null still comes back as the constructor default, as it always did.
    /// </summary>
    /// <remarks>
    /// Internal for the SDK wrappers of the metadata reads too (<c>Xrmd.Core</c>: RetrieveEntity, RetrieveAttribute, RetrieveAllEntities),
    /// which bridge the model copies of the reads and carry the same gap.
    /// </remarks>
    internal static void RestoreNulls(object copy, IReadOnlyList<string> nulled)
    {
        ArgumentNullException.ThrowIfNull(copy);
        foreach (var property in nulled) SdkProperty.Set(copy, property, null);
    }

    /// <summary>
    /// <see cref="RestoreNulls(object, IReadOnlyList{string})"/> on the bridged copy of a table: on the table and on each of its
    /// attributes (in the order of the copy's attributes).
    /// </summary>
    internal static void RestoreNulls(EntityMetadata copy, NulledSettings nulled)
    {
        ArgumentNullException.ThrowIfNull(copy);
        ArgumentNullException.ThrowIfNull(nulled);
        RestoreNulls((object)copy, nulled.Properties);
        for (var i = 0; i < nulled.Attributes.Count; i++) RestoreNulls(copy.Attributes[i], nulled.Attributes[i]);
    }

    /// <summary>The SDK twin of <see cref="AttributeDefaults(ColumnDefinition)"/>.</summary>
    internal static IReadOnlyDictionary<string, string> AttributeDefaults(AttributeMetadata attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        // Bridges the whole column (SdkTwin.Model) to learn its model type: a cost paid on CreateEntity/CreateAttribute/CreateOneToMany validation, acceptable until S.2i.
        return AttributeDefaults(SdkTwin.Model(attribute));
    }
}
