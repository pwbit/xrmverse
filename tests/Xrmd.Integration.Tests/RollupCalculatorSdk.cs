using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Records;

namespace Xrmd.Core.Rollups;

/// <summary>
/// Test-side twin (S.2e4a, Decision 5, as <see cref="Xrmd.Pipeline.PipelineCoreSdk"/> in S.2e3c3b1): the SDK form of
/// <see cref="RollupCalculator.CalculateOneAsync(RecordReference, string, CancellationToken)"/> that the integration tests called before
/// the calculator moved onto the model. The product has no SDK form of the calculator; the tests keep reading as they did.
/// </summary>
internal static class RollupCalculatorSdk
{
    /// <summary>
    /// <see cref="RollupCalculator.CalculateOneAsync(RecordReference, string, CancellationToken)"/> with the reference read in and the
    /// record written out through a new <see cref="SdkMirror"/>.
    /// </summary>
    public static async Task<Entity> CalculateOneAsync(this RollupCalculator calculator, EntityReference target, string attribute,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(calculator);
        ArgumentNullException.ThrowIfNull(target);
        var mirror = new SdkMirror();
        var record = await calculator.CalculateOneAsync((RecordReference)mirror.In(target)!, attribute, ct);
        return (Entity)mirror.Out(record)!;
    }
}
