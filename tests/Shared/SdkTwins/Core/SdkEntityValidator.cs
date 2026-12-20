using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Core.Validation;

/// <summary>
/// The test copies of the SDK twins of <see cref="EntityValidator"/> (S.2i2b, Decision 5). Each reads its arguments in and calls the
/// model body.
/// </summary>
internal static class SdkEntityValidator
{
    /// <summary>
    /// The SDK twin of <see cref="EntityValidator.Validate(Xrmd.Model.Records.Record, TableDefinition, IReadOnlyDictionary{string, ColumnDefinition}, bool)"/>:
    /// the entity read in through a mirror (which carries a null item of a party list, so the validation refuses it as before), the
    /// metadata looked up.
    /// </summary>
    /// <exception cref="XrmdFaultException">InvalidArgument (400) naming the offending attribute.</exception>
    public static void Validate(Entity e, EntityMetadata m, IReadOnlyDictionary<string, AttributeMetadata> attrs, bool isCreate)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(m);
        ArgumentNullException.ThrowIfNull(attrs);
        var columns = new Dictionary<string, ColumnDefinition>(StringComparer.Ordinal);
        foreach (var (name, a) in attrs) columns[name] = a.ToModel();
        EntityValidator.Validate((Xrmd.Model.Records.Record)new SdkMirror().In(e)!, m.ToModel(), columns, isCreate);
    }

    /// <summary>The SDK twin of <see cref="EntityValidator.IsWritable(ColumnDefinition, bool)"/>.</summary>
    public static bool IsWritable(AttributeMetadata a, bool isCreate)
    {
        ArgumentNullException.ThrowIfNull(a);
        return EntityValidator.IsWritable(a.ToModel(), isCreate);
    }
}
