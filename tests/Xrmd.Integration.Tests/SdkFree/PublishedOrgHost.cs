using System.Diagnostics;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests.SdkFree;

/// <summary>
/// The start of a published host that serves one organization on a database of its own (S.3, Decision 2): shared by the SDK-free
/// probe and the acceptance of extensions in an organization on the xrmverse SDK.
/// </summary>
internal static class PublishedOrgHost
{
    /// <summary>
    /// The start info of the published host with the SDK folder <paramref name="sdk"/>, <c>Sdk:Mode</c> <paramref name="mode"/>, the
    /// base URL <paramref name="url"/>, the database <paramref name="database"/> of the fixture's server and the file storage folder
    /// <paramref name="filesFolder"/>, which the caller creates and deletes: development auth, the fixture's organization and
    /// administrator as seed, the async worker off and webhooks allowed on any port.
    /// </summary>
    public static async Task<ProcessStartInfo> StartInfoAsync(XrmdFixture fx, string sdk, string mode, string url, string database,
        string filesFolder)
    {
        var psi = await PublishedApps.HostStartInfoAsync(sdk);
        psi.Environment.Remove("XRMD_SDK_MODE");
        psi.Environment["Sdk__Mode"] = mode;
        psi.Environment["ASPNETCORE_URLS"] = url;
        psi.Environment["ConnectionStrings__Org"] = TestProvider.WithDatabase(fx.ConnectionString, database);
        psi.Environment["Storage__Provider"] = TestProvider.Setting(fx.Provider);
        psi.Environment["Auth__Mode"] = "Development";
        psi.Environment["Auth__Audience"] = url;
        psi.Environment["Auth__DevSigningKey"] = DevTokenFactory.SigningKey;
        psi.Environment["Seed__OrgName"] = XrmdFixture.OrgName;
        psi.Environment["Seed__AdminObjectId"] = fx.AdminObjectId.ToString();
        psi.Environment["Seed__AdminName"] = XrmdFixture.AdminName;
        psi.Environment["Pipeline__AsyncWorkerEnabled"] = "false";
        psi.Environment["Pipeline__WebhookAllowAnyPort"] = "true";
        psi.Environment["Files__FileSystem__Root"] = filesFolder;
        return psi;
    }
}
