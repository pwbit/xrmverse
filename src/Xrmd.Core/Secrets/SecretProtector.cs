using System.Security.Cryptography;
using System.Text;

namespace Xrmd.Core.Secrets;

/// <summary>A secret cannot be protected or unprotected: wrong or invalid key, another purpose or organization, a tampered or malformed value. Never carries the key or a plaintext.</summary>
public sealed class SecretProtectionException : Exception
{
    public SecretProtectionException(string message) : base(message) { }
}

/// <summary>
/// X.17a: encrypts a secret at rest with the installation's key (<c>XRMD_SECRETS_KEY</c>). A protected value is
/// <c>v1:{keyId}:{base64(nonce|ciphertext|tag)}</c>: AES-256-GCM, a 12-byte random nonce, associated data
/// <c>"{purpose}|{organization}"</c> (a value cannot be moved to another purpose or organization), key id the first 8 hex
/// characters of the SHA-256 of the key. Generic: the Git credential is its first user.
/// </summary>
public sealed class SecretProtector
{
    /// <summary>The configuration key and environment variable that holds the installation key, base64 of 32 bytes.</summary>
    public const string KeySetting = "XRMD_SECRETS_KEY";

    private const string Version = "v1";
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;

    private readonly byte[] _key;

    public SecretProtector(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyLength)
            throw new SecretProtectionException($"The secrets key must be {KeyLength} bytes (a base64 value of {KeyLength} random bytes).");
        _key = key.ToArray();
        KeyId = Convert.ToHexString(SHA256.HashData(_key))[..8].ToLowerInvariant();
    }

    /// <summary>The first 8 hex characters of the SHA-256 of the key: names the key a value was protected with, never reveals it.</summary>
    public string KeyId { get; }

    /// <summary>
    /// The protector of a base64 key; null when <paramref name="base64"/> is null or blank (no key: nothing can be protected).
    /// Throws <see cref="SecretProtectionException"/> for a value that is not base64 of 32 bytes: a wrong key is refused explicitly.
    /// </summary>
    public static SecretProtector? FromEnvironment(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        var bytes = new byte[KeyLength + 1];
        if (!Convert.TryFromBase64String(base64.Trim(), bytes, out var written))
        {
            // Too long for the 33-byte buffer also lands here: one message for both, never the value.
            throw new SecretProtectionException(
                $"{KeySetting} is not valid: it must be the base64 of {KeyLength} random bytes (for example `openssl rand -base64 {KeyLength}`).");
        }
        try
        {
            if (written != KeyLength)
                throw new SecretProtectionException($"{KeySetting} is not valid: it must be the base64 of {KeyLength} bytes, not {written}.");
            return new SecretProtector(bytes.AsSpan(0, KeyLength));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public string Protect(string purpose, string organization, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var payload = new byte[NonceLength + plain.Length + TagLength];
        var nonce = payload.AsSpan(0, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        try
        {
            using var aes = new AesGcm(_key, TagLength);
            aes.Encrypt(nonce, plain, payload.AsSpan(NonceLength, plain.Length), payload.AsSpan(NonceLength + plain.Length, TagLength), AssociatedData(purpose, organization));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
        return $"{Version}:{KeyId}:{Convert.ToBase64String(payload)}";
    }

    public string Unprotect(string purpose, string organization, string protectedValue)
    {
        var parts = (protectedValue ?? "").Split(':', 3);
        if (parts.Length != 3 || parts[0] != Version)
            throw new SecretProtectionException($"The protected value is malformed (expected {Version}:<key id>:<payload>).");
        if (!string.Equals(parts[1], KeyId, StringComparison.Ordinal))
            throw new SecretProtectionException($"The value was protected with another key (id {parts[1]}); the current key has id {KeyId}.");
        var payload = new byte[parts[2].Length];
        if (!Convert.TryFromBase64String(parts[2], payload, out var length) || length < NonceLength + TagLength)
            throw new SecretProtectionException("The protected value is malformed (payload).");
        var plain = new byte[length - NonceLength - TagLength];
        try
        {
            using var aes = new AesGcm(_key, TagLength);
            aes.Decrypt(payload.AsSpan(0, NonceLength), payload.AsSpan(NonceLength, plain.Length), payload.AsSpan(NonceLength + plain.Length, TagLength), plain, AssociatedData(purpose, organization));
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException)
        {
            throw new SecretProtectionException("The protected value cannot be decrypted: it was changed, or it belongs to another purpose or organization.");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static byte[] AssociatedData(string purpose, string organization) => Encoding.UTF8.GetBytes($"{purpose}|{organization}");
}

/// <summary>The host's singleton for the installation key: <see cref="Protector"/> is null when <c>XRMD_SECRETS_KEY</c> is not set.</summary>
public sealed record SecretProtectorHolder(SecretProtector? Protector);
