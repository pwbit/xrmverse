using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Core;

/// <summary>The test copy of the SDK twin of <see cref="CurrencySnapshot.FormatFor(MoneyColumn, Guid?)"/> (S.2i2b, Decision 5).</summary>
internal static class SdkCurrencySnapshotTestExtensions
{
    /// <summary>The SDK twin of <see cref="CurrencySnapshot.FormatFor(MoneyColumn, Guid?)"/>: its column read as the model.</summary>
    public static MoneyFormat? FormatFor(this CurrencySnapshot snapshot, MoneyAttributeMetadata a, Guid? currencyId)
    {
        ArgumentNullException.ThrowIfNull(a);
        return snapshot.FormatFor((MoneyColumn)a.ToModel(), currencyId);
    }
}
