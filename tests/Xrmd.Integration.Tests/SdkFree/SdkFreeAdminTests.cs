using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests.SdkFree;

/// <summary>Plan S.2a, Task 3: health and doctor report the SDK mode, and touch no SDK type in mode <c>none</c>.</summary>
[Collection("xrmd")]
public sealed class SdkFreeAdminTests(XrmdFixture fx)
{
    [Fact]
    public async Task Health_in_mode_none_reports_the_mode_and_no_sdk_version()
    {
        await using var app = NewSdkFreeApp();
        var health = await GetAsync(app, "/admin/health");

        health["sdkMode"]!.GetValue<string>().Should().Be("none");
        health.ContainsKey("sdkVersion").Should().BeTrue("the field stays, null");
        health["sdkVersion"].Should().BeNull();
    }

    [Fact]
    public async Task Doctor_in_mode_none_reports_the_sdk_checks_as_not_used()
    {
        await using var app = NewSdkFreeApp();
        var doctor = await GetAsync(app, "/admin/doctor");

        foreach (var name in new[] { "sdk", "sdk-workflow" })
        {
            var check = doctor["checks"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == name)!;
            check["status"]!.GetValue<string>().Should().Be("ok");
            check["detail"]!.GetValue<string>().Should().Be(SdkFreeMessages.NotUsed);
        }
    }

    [Fact]
    public async Task Health_in_the_default_mode_reports_standard_and_the_sdk_version()
    {
        var res = await fx.Client.SendAsync(Authorized(fx.Client.BaseAddress!, "/admin/health"));
        var health = JsonNode.Parse(await res.Content.ReadAsStringAsync())!.AsObject();

        health["sdkMode"]!.GetValue<string>().Should().Be("standard");
        health["sdkVersion"]!.GetValue<string>().Should().Be(SdkPackage.XrmSdkFileVersion);
    }

    [Fact]
    public async Task Two_organizations_report_each_its_own_sdk()
    {
        // (S.2m1, Decision 9): each organization's process reports its own SDK; here an organization on the xrmverse SDK and the
        // fixture's organization on the Microsoft SDK run in the same test process.
        await using var none = NewSdkFreeApp();

        var noneHealth = await GetAsync(none, "/admin/health");
        noneHealth["sdkMode"]!.GetValue<string>().Should().Be("none");
        noneHealth["sdkVersion"].Should().BeNull();

        var standardHealth = await GetAsync(fx.Client, "/admin/health");
        standardHealth["sdkMode"]!.GetValue<string>().Should().Be("standard");
        standardHealth["sdkVersion"].Should().NotBeNull();

        SdkCheck(await GetAsync(none, "/admin/doctor"))["detail"]!.GetValue<string>().Should().Be(SdkFreeMessages.NotUsed);
        var standardDetail = SdkCheck(await GetAsync(fx.Client, "/admin/doctor"))["detail"];
        standardDetail.Should().NotBeNull();
        standardDetail!.GetValue<string>().Should().NotBe(SdkFreeMessages.NotUsed);
    }

    [Fact]
    public async Task Doctor_in_mode_none_reports_a_plugin_assembly_row_as_an_error()
    {
        // (S.2i3c2, Decision 6) A plug-in assembly row in an organization on the xrmverse SDK: its check is an error with the
        // refusal's text, and every other check is still reported.
        await using var app = NewSdkFreeApp();
        var before = Names(await GetAsync(app, "/admin/doctor"));
        var caller = await TestServices.CallerAsync(app.Services, fx.AdminObjectId);
        await using (var conn = await app.Services.GetRequiredService<IDbConnectionFactory>().OpenAsync())
        {
            using var scope = app.Services.CreateScope();
            // Written by the core operation, past the registration rules (an assembly registered while the server was standard).
            await scope.ServiceProvider.GetRequiredService<CoreOperations>().CreateAsync(new DataSession(conn, null), caller,
                new Entity("pluginassembly", Guid.NewGuid())
                {
                    ["name"] = "Xrmd.TestPlugins",
                    ["content"] = Convert.ToBase64String(PluginTestHelper.TestPluginBytes),
                    ["sourcetype"] = new OptionSetValue(0),
                    ["isolationmode"] = new OptionSetValue(2),
                }, default);
        }

        var doctor = await GetAsync(app, "/admin/doctor");

        var check = doctor["checks"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "pluginAssembly:Xrmd.TestPlugins")!;
        check["status"]!.GetValue<string>().Should().Be("error");
        check["detail"]!.GetValue<string>().Should().Be(SdkFreeMessages.PluginAssembly);
        Names(doctor).Should().BeEquivalentTo(before.Append("pluginAssembly:Xrmd.TestPlugins"));
    }

    private static List<string> Names(JsonObject doctor) =>
        doctor["checks"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()).ToList();

    private static JsonNode SdkCheck(JsonObject doctor) =>
        doctor["checks"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "sdk")!;

    private WebApplicationFactory<Program> NewSdkFreeApp() => fx.WithOwnDatabase(b => b.UseSetting("Sdk:Mode", "none"));

    private async Task<JsonObject> GetAsync(WebApplicationFactory<Program> app, string path)
    {
        using var client = app.CreateClient();
        return await GetAsync(client, path);
    }

    private async Task<JsonObject> GetAsync(HttpClient client, string path)
    {
        var res = await client.SendAsync(Authorized(client.BaseAddress!, path));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return JsonNode.Parse(await res.Content.ReadAsStringAsync())!.AsObject();
    }

    private HttpRequestMessage Authorized(Uri baseUrl, string path)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, baseUrl.ToString()));
        return req;
    }
}
