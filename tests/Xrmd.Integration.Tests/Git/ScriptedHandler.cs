using System.Net;
using System.Text;
using System.Text.Json;

namespace Xrmd.Integration.Tests.Git;

/// <summary>A request as the scripted handler saw it.</summary>
internal sealed record SeenRequest(string Method, string Path, string RawPath, string Query, string Body, string? Authorization, IReadOnlyDictionary<string, string> Headers);

/// <summary>A scripted <see cref="HttpMessageHandler"/>: routes by method and unescaped path; an unscripted request or a merge endpoint fails the test.</summary>
internal sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly List<(string Method, string Path, Func<SeenRequest, HttpResponseMessage> Reply)> _routes = [];
    public List<SeenRequest> Requests { get; } = [];

    public ScriptedHandler On(string method, string path, Func<SeenRequest, HttpResponseMessage> reply) { _routes.Add((method, path, reply)); return this; }
    public ScriptedHandler On(string method, string path, HttpStatusCode status, object? json = null) => On(method, path, _ => Json(status, json));

    public static HttpResponseMessage Json(HttpStatusCode status, object? json) =>
        new(status) { Content = new StringContent(json is null ? "{}" : JsonSerializer.Serialize(json), Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var raw = request.RequestUri!.AbsolutePath;
        var path = Uri.UnescapeDataString(raw);
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var seen = new SeenRequest(request.Method.Method, path, raw, request.RequestUri.Query, body, request.Headers.Authorization?.ToString(), headers);
        lock (Requests) Requests.Add(seen);
        if (System.Text.RegularExpressions.Regex.IsMatch(path, @"/merges$|/merge$|/merge_requests/\d+/merge$|/pullrequests/\d+$") && request.Method != HttpMethod.Get)
            throw new Xunit.Sdk.XunitException("A merge/complete endpoint was called: " + path);
        foreach (var (method, route, reply) in _routes)
            if (method == seen.Method && route == path) return reply(seen);
        throw new Xunit.Sdk.XunitException($"Unscripted request {seen.Method} {path}{seen.Query}");
    }
}
