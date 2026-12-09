using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Xrmd.Admin.Git.Hosts;

/// <summary>
/// GitHub App installation tokens: an RS256 JWT (<c>iat</c> now - 60 s, <c>exp</c> now + 9 min, <c>iss</c> the app id) is exchanged for an installation
/// token, cached until 5 minutes before its expiry. Neither the JWT nor the token is logged or put in a message.
/// </summary>
public sealed class GitHubAppTokens(HttpClient http, Uri apiBase, TimeProvider? time = null)
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (string Token, DateTimeOffset Expires)> _cache = [];

    public async Task<string> GetAsync(string appId, string installationId, string privateKeyPem, CancellationToken ct)
    {
        var key = Key(appId, installationId, privateKeyPem);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cache.TryGetValue(key, out var hit) && _time.GetUtcNow() < hit.Expires - RefreshMargin) return hit.Token;

            var jwt = CreateJwt(appId, privateKeyPem, _time.GetUtcNow());
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(apiBase, $"app/installations/{Uri.EscapeDataString(installationId)}/access_tokens"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            GitHubClient.AddCommonHeaders(request);
            using var response = await GitHubClient.SendAsync(http, request, ct).ConfigureAwait(false);
            GitHubClient.ThrowIfFailed(response, "GitHub App token request", notFoundIsAuth: true);
            var json = await GitHubClient.ReadJsonAsync(response, ct).ConfigureAwait(false);
            var token = json.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (string.IsNullOrEmpty(token) || !json.TryGetProperty("expires_at", out var e) || !e.TryGetDateTimeOffset(out var expires))
                throw new GitHostUnavailableException("GitHub App token request: the answer is not usable.");
            _cache[key] = (token, expires);
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token (the host answered 401 for it).</summary>
    public async Task EvictAsync(string appId, string installationId, string privateKeyPem, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _cache.Remove(Key(appId, installationId, privateKeyPem));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The cache key: app, installation and a SHA-256 fingerprint of the private key, so a changed key never serves a token minted with the old one.</summary>
    private static string Key(string appId, string installationId, string privateKeyPem) =>
        appId + "/" + installationId + "/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(privateKeyPem)));

    /// <summary>The signed JWT for the app (exposed for tests).</summary>
    internal static string CreateJwt(string appId, string privateKeyPem, DateTimeOffset now)
    {
        static string B64(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = B64(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}"""));
        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iat"] = now.AddSeconds(-60).ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(9).ToUnixTimeSeconds(),
            ["iss"] = appId,
        }));
        var signingInput = header + "." + payload;
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(privateKeyPem);
            var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return signingInput + "." + B64(signature);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            throw new GitHostAuthException("The GitHub App private key cannot be used.");
        }
    }
}
