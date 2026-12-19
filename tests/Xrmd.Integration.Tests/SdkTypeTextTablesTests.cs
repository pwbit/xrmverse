using System.Reflection;
using Xrmd.Admin.Migration.Import;

namespace Xrmd.Integration.Tests;

/// <summary>Ties the Admin copy of the SDK type text table to the Web API's (S.2h2b2, Decision 6).</summary>
public sealed class SdkTypeTextTablesTests
{
    [Fact]
    public void TheTwoTablesHoldTheSameEntries()
    {
        var webApi = Assembly.Load("Xrmd.WebApi").GetType("Xrmd.WebApi.MetadataBodies", throwOnError: true)!;
        const BindingFlags Flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var original = (IReadOnlyDictionary<string, string>)webApi.GetProperty("SdkTypeTexts", Flags)!.GetValue(null)!;
        var copy = (IReadOnlyDictionary<string, string>)typeof(SourceMetadataConverter).GetField("SdkTypeTexts", Flags)!.GetValue(null)!;

        Assert.NotEmpty(original);
        Assert.Equal(original.OrderBy(e => e.Key, StringComparer.Ordinal), copy.OrderBy(e => e.Key, StringComparer.Ordinal));
    }
}
