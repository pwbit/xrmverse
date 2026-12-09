using System.Net;
using System.Text.Json;

namespace Xrmd.Admin.Git.Hosts;

/// <summary>
/// The HTTP plumbing and the status mapping shared by the host clients. Messages carry the status code and a fixed text only, never a header,
/// a token or a response body. Mapping: 401, 403 (not rate limited) and 203 (Azure DevOps answers a refused token with a sign-in page) are
/// <see cref="GitHostAuthException"/>; 404 on the token request or the repository itself is <see cref="GitHostAuthException"/> too (the worker does not
/// retry it); 409 is <see cref="GitHostConflictException"/>; 422 is a conflict only where the caller says so, else <see cref="GitHostRequestException"/>;
/// 400 is <see cref="GitHostRequestException"/>; 429, 5xx, a rate limited 403 and everything else are <see cref="GitHostUnavailableException"/>.
/// </summary>
internal static class GitHostHttp
{
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, string host, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            throw new GitHostUnavailableException($"The {host} host cannot be reached.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GitHostUnavailableException($"The {host} host did not answer in time.");
        }
    }

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, string host, CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
            return doc.RootElement.Clone();
        }
        catch (Exception e) when (e is JsonException or HttpRequestException)
        {
            throw new GitHostUnavailableException($"The {host} answer is not usable.");
        }
    }

    /// <summary>True when the (error) body contains <paramref name="text"/>; only used to choose an exception, never put in a message.</summary>
    public static async Task<bool> BodyContainsAsync(HttpResponseMessage response, string text, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return body.Contains(text, StringComparison.OrdinalIgnoreCase);
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    public static void ThrowIfFailed(HttpResponseMessage response, string what, bool notFoundIsAuth = false, bool unprocessableIsConflict = false)
    {
        var code = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.NonAuthoritativeInformation)
            throw new GitHostAuthException($"{what}: the credential was refused ({code}).");
        if (response.IsSuccessStatusCode) return;
        var rateLimited = response.Headers.RetryAfter is not null
            || (response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) && remaining.FirstOrDefault() == "0");
        throw response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new GitHostAuthException($"{what}: the credential was refused ({code})."),
            HttpStatusCode.Forbidden when !rateLimited => new GitHostAuthException($"{what}: the credential was refused ({code})."),
            HttpStatusCode.NotFound when notFoundIsAuth => new GitHostAuthException($"{what}: repository not found or not accessible ({code})."),
            HttpStatusCode.Conflict => new GitHostConflictException($"{what}: the host rejected the request ({code})."),
            HttpStatusCode.UnprocessableEntity when unprocessableIsConflict => new GitHostConflictException($"{what}: the host rejected the request ({code})."),
            HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest => new GitHostRequestException($"{what}: the host refused the request ({code})."),
            _ => new GitHostUnavailableException($"{what}: the host answered {code}."),
        };
    }
}
