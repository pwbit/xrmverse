using System.Text.Json;
using Microsoft.Xrm.Sdk;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;

namespace Xrmd.Solution.Tests;

/// <summary>
/// The model twins of the SDK values the tests build for the package (S.2g2b, Decision 10): the JSON round trip of
/// <c>SdkTwin.Model</c>, through the public serializers (<see cref="MetadataSerializer"/>, <see cref="MetadataJson"/>).
/// </summary>
internal static class ModelTwin
{
    public static LabelSet Of(Label label) => Json<LabelSet>(label);

    public static ManagedFlag Of(BooleanManagedProperty flag) => Json<ManagedFlag>(flag);

    private static T Json<T>(object sdk) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(sdk, sdk.GetType(), MetadataSerializer.Options), MetadataJson.Options)!;
}
