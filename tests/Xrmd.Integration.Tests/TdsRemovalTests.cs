using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xrmd.Host;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The SQL (TDS) endpoint was removed (S.2r2, Decision 5): a host still configured with <c>Tds:*</c> settings starts, serves the
/// Web API, says once that the settings are ignored, and nothing listens on the former port.
/// </summary>
[Collection("xrmd")]
public sealed class TdsRemovalTests(XrmdFixture fx)
{
    [Fact]
    public async Task Leftover_tds_settings_are_ignored_with_one_warning()
    {
        var port = FreePort();
        var log = new RequestLogCollector();
        await using var app = fx.WithOwnDatabase(b =>
        {
            b.UseSetting("Tds:Port", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting("Tds:CertificatePath", "/nonexistent/tds.crt");
            b.UseSetting("Tds:PrivateKeyPath", "/nonexistent/tds.key");
            b.ConfigureLogging(l => l.AddProvider(log));
        });

        (await WhoAmIAsync(app.CreateClient())).Should().Be(HttpStatusCode.OK);

        log.Drain().Where(l => l == "[xrmd Warning] " + TdsRemoval.SettingsIgnored).Should().ContainSingle();
        using var tcp = new TcpClient();
        var connect = async () => await tcp.ConnectAsync(IPAddress.Loopback, port);
        (await connect.Should().ThrowAsync<SocketException>()).Which.SocketErrorCode.Should().Be(SocketError.ConnectionRefused);
    }

    [Fact]
    public async Task A_host_without_tds_settings_does_not_warn()
    {
        var log = new RequestLogCollector();
        await using var app = fx.WithOwnDatabase(b => b.ConfigureLogging(l => l.AddProvider(log)));

        (await WhoAmIAsync(app.CreateClient())).Should().Be(HttpStatusCode.OK);

        log.Drain().Should().NotContain(l => l.Contains(TdsRemoval.SettingsIgnored));
    }

    private async Task<HttpStatusCode> WhoAmIAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/data/v9.2/WhoAmI");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl));
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    /// <summary>A loopback port nothing listens on: bound by the system, then released.</summary>
    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
