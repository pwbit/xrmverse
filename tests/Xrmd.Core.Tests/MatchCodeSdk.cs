using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Duplicates;
using Xrmd.Metadata.Sdk;

namespace Xrmd.Core.Tests;

/// <summary>
/// Test-side twin (S.2e4b, Decision 2, as <c>RollupCalculatorSdk</c> in S.2e4a): the SDK form of <see cref="MatchCode"/> that the unit
/// tests called before the match codes moved onto the model. The product has no SDK form of the match codes; the tests keep their SDK
/// inputs, read in through <see cref="SdkRecords.ValueToModel"/> (values) and <see cref="SdkMetadataView.ToModel(AttributeMetadata)"/>
/// (columns).
/// </summary>
internal static class MatchCodeSdk
{
    /// <summary><see cref="MatchCode.Compute"/> with each value and each column read in.</summary>
    public static byte[]? Compute(PublishedRule rule, MatchSide side, Func<string, object?> value, Func<string, AttributeMetadata> attribute)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(attribute);
        return MatchCode.Compute(rule, side, name => SdkRecords.ValueToModel(value(name)), name => attribute(name).ToModel());
    }

    /// <summary><see cref="MatchCode.Normalize"/> with the value and the column read in.</summary>
    public static string? Normalize(object? value, AttributeMetadata attribute, DuplicateRuleCondition c, bool caseSensitive)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        return MatchCode.Normalize(SdkRecords.ValueToModel(value), attribute.ToModel(), c, caseSensitive);
    }
}
