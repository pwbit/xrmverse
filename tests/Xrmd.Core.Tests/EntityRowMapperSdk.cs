using System.Data.Common;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Core.Tests;

/// <summary>
/// Test-side twin (S.2e4b, Decision 3): the SDK form of <see cref="EntityRowMapper.ToParameters"/> that the unit tests called, moved
/// verbatim from the product (<c>src/Xrmd.Core/Sdk/EntityRowMapper.Sdk.cs</c>, deleted once the match codes, its last product caller of
/// the SDK twins, moved onto the model). It reads its arguments in and calls the model body, so there is one body.
/// </summary>
internal static class EntityRowMapperSdk
{
    /// <summary>
    /// The SDK twin of <see cref="EntityRowMapper.ToParameters(Model.Records.Record, IReadOnlyDictionary{string, ColumnDefinition}, Func{string, TableDefinition?})"/>:
    /// the entity read in once, with the attributes it holds.
    /// </summary>
    /// <param name="entityOf">Resolves entity metadata by logical name (object type codes of polymorphic targets).</param>
    /// <exception cref="XrmdFaultException">InvalidArgument for a polymorphic target with no metadata.</exception>
    public static IReadOnlyList<DbParameter> ToParameters(
        Entity e, IReadOnlyDictionary<string, AttributeMetadata> attrs, Func<string, EntityMetadata?> entityOf)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(attrs);
        var columns = new Dictionary<string, ColumnDefinition>(StringComparer.Ordinal);
        foreach (var name in e.Attributes.Keys) columns[name] = attrs[name].ToModel();
        return EntityRowMapper.ToParameters(e.ToModel(), columns, name => entityOf(name)?.ToModel());
    }
}
