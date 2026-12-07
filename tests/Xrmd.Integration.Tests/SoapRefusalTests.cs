using System.Net;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Xrmd.WebApi;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The SOAP organization service is removed (S.2r1, Decision 1): its route answers the same refusal, HTTP 501 with a SOAP fault that
/// points to the Web API, in every organization and whatever the request carries.
/// </summary>
[Collection("xrmd")]
public sealed class SoapRefusalTests(XrmdFixture fx)
{
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Contracts = "http://schemas.microsoft.com/xrm/2011/Contracts";

    /// <summary>The <c>Execute</c> envelope of a <c>WhoAmIRequest</c> as a Dataverse SDK client writes it.</summary>
    private const string WhoAmIEnvelope =
        """<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><Execute xmlns="http://schemas.microsoft.com/xrm/2011/Contracts/Services">"""
        + """<request xmlns:d1p1="http://schemas.microsoft.com/xrm/2011/Contracts" xmlns:i="http://www.w3.org/2001/XMLSchema-instance" """
        + """xmlns:d1p2="http://schemas.microsoft.com/crm/2011/Contracts" i:type="d1p2:WhoAmIRequest">"""
        + """<d1p1:Parameters xmlns:d2p1="http://schemas.datacontract.org/2004/07/System.Collections.Generic" />"""
        + """<d1p1:RequestId i:nil="true" /><d1p1:RequestName>WhoAmI</d1p1:RequestName></request></Execute></s:Body></s:Envelope>""";

    private const string ExecuteAction = "\"http://schemas.microsoft.com/xrm/2011/Contracts/Services/IOrganizationService/Execute\"";

    /// <summary>
    /// A request to the SOAP route as a client sends it: <paramref name="content"/> (by default the <c>Execute</c> envelope of a
    /// <c>WhoAmIRequest</c>, <c>text/xml; charset=utf-8</c>), the <c>SOAPAction</c> header and, when given, the bearer token.
    /// </summary>
    internal static HttpRequestMessage SoapRequest(string? bearer, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, OrganizationSoapRefusal.Route.TrimStart('/'))
        {
            Content = content ?? new StringContent(WhoAmIEnvelope, Encoding.UTF8, "text/xml"),
        };
        req.Headers.TryAddWithoutValidation("SOAPAction", ExecuteAction);
        if (bearer is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return req;
    }

    /// <summary>Asserts that <paramref name="res"/> is the refusal of the SOAP route.</summary>
    internal static async Task ShouldBeTheRefusalAsync(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.NotImplemented, text);
        res.Content.Headers.ContentType!.MediaType.Should().Be("text/xml");
        res.Content.Headers.ContentType.CharSet.Should().Be("utf-8");
        var fault = XDocument.Parse(text).Root!.Element(Soap + "Body")!.Element(Soap + "Fault")!;
        ((string)fault.Element("faultcode")!).Should().Be("s:Client");
        var faultString = fault.Element("faultstring")!;
        ((string)faultString).Should().Be(OrganizationSoapRefusal.Message);
        ((string)faultString.Attribute(XNamespace.Xml + "lang")!).Should().Be("en-US");
        var detail = fault.Element("detail")!.Element(Contracts + "OrganizationServiceFault")!;
        ((string)detail.Element(Contracts + "ErrorCode")!).Should().Be("-2146891520");
        ((string)detail.Element(Contracts + "HelpLink")!).Should().Be(OrganizationSoapRefusal.DocsLink);
        ((string)detail.Element(Contracts + "Message")!).Should().Be(OrganizationSoapRefusal.Message);
        // The SDK's own data contract reads the hand-written detail (what a Dataverse SDK client raises as FaultException<OrganizationServiceFault>).
        using var reader = detail.CreateReader();
        var parsed = (OrganizationServiceFault)new DataContractSerializer(typeof(OrganizationServiceFault)).ReadObject(reader)!;
        parsed.ErrorCode.Should().Be(unchecked((int)0x80090900));
        parsed.Message.Should().Be(OrganizationSoapRefusal.Message);
    }

    private string Token(Guid objectId) => DevTokenFactory.Create(objectId, fx.Client.BaseAddress!.ToString());

    [Fact]
    public async Task Soap_is_refused_in_every_organization()
    {
        using var req = SoapRequest(Token(fx.AdminObjectId));
        using var res = await fx.Client.SendAsync(req);
        await ShouldBeTheRefusalAsync(res);
    }

    [Fact]
    public async Task Soap_refusal_ignores_the_body()
    {
        static HttpContent Text(string body, string mediaType) => new StringContent(body, Encoding.UTF8, mediaType);
        var empty = new ByteArrayContent([]);
        empty.Headers.ContentType = MediaTypeHeaderValue.Parse("text/xml; charset=utf-8");
        var bodies = new (string Name, Func<HttpRequestMessage> Request)[]
        {
            ("no content", () => { var r = SoapRequest(Token(fx.AdminObjectId)); r.Content = null; return r; }),
            ("empty", () => SoapRequest(Token(fx.AdminObjectId), empty)),
            ("not xml", () => SoapRequest(Token(fx.AdminObjectId), Text("not xml", "text/xml"))),
            ("SOAP 1.2 content type", () => SoapRequest(Token(fx.AdminObjectId), Text(WhoAmIEnvelope, "application/soap+xml"))),
            ("2 MB", () => SoapRequest(Token(fx.AdminObjectId), Text(new string('x', 2 * 1024 * 1024), "text/xml"))),
        };

        foreach (var (name, request) in bodies)
        {
            using var _ = new FluentAssertions.Execution.AssertionScope(name);
            using var req = request();
            using var res = await fx.Client.SendAsync(req);
            await ShouldBeTheRefusalAsync(res);
        }
    }

    [Fact]
    public async Task Soap_refusal_for_a_non_member()
    {
        using var req = SoapRequest(Token(Guid.NewGuid()));
        using var res = await fx.Client.SendAsync(req);
        await ShouldBeTheRefusalAsync(res);
    }

    [Fact]
    public async Task Soap_without_token_is_401()
    {
        using var req = SoapRequest(bearer: null);
        using var res = await fx.Client.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Neighbouring_paths_answer_as_today()
    {
        foreach (var path in new[] { "XRMServices/2011/Organization.svc", "XRMServices/2011/OrganizationData.svc" })
        {
            using var req = SoapRequest(Token(fx.AdminObjectId));
            req.RequestUri = new Uri(path, UriKind.Relative);
            using var res = await fx.Client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.NotFound, path);
        }

        using var get = new HttpRequestMessage(HttpMethod.Get, OrganizationSoapRefusal.Route.TrimStart('/'));
        get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(fx.AdminObjectId));
        using var getResponse = await fx.Client.SendAsync(get);
        getResponse.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }
}
