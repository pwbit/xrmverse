using System.Security.Cryptography;
using FluentAssertions;
using Xrmd.Core.Secrets;

namespace Xrmd.Core.Tests.Secrets;

/// <summary>X.17a task 1: the installation's secret protector, <c>v1:{keyId}:{base64(nonce|ciphertext|tag)}</c> (AES-256-GCM).</summary>
public class SecretProtectorTests
{
    private static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    [Fact]
    public void Round_trips()
    {
        var protector = new SecretProtector(NewKey());

        var value = protector.Protect("git-credential", "acme", "ghp_secret-token é中");

        protector.Unprotect("git-credential", "acme", value).Should().Be("ghp_secret-token é中");
        value.Should().NotContain("ghp_secret");
        protector.Unprotect("git-credential", "acme", protector.Protect("git-credential", "acme", "")).Should().BeEmpty();
    }

    [Fact]
    public void Nonce_is_random()
    {
        var protector = new SecretProtector(NewKey());

        protector.Protect("p", "o", "same").Should().NotBe(protector.Protect("p", "o", "same"));
    }

    [Fact]
    public void Other_key_fails()
    {
        var value = new SecretProtector(NewKey()).Protect("p", "o", "x");

        var act = () => new SecretProtector(NewKey()).Unprotect("p", "o", value);

        act.Should().Throw<SecretProtectionException>();
    }

    [Theory]
    [InlineData("other", "o")]
    [InlineData("p", "other")]
    public void Other_purpose_or_organization_fails(string purpose, string organization)
    {
        var protector = new SecretProtector(NewKey());
        var value = protector.Protect("p", "o", "x");

        var act = () => protector.Unprotect(purpose, organization, value);

        act.Should().Throw<SecretProtectionException>();
    }

    [Fact]
    public void Tampered_byte_fails()
    {
        var protector = new SecretProtector(NewKey());
        var value = protector.Protect("p", "o", "payload");
        var parts = value.Split(':', 3);
        var bytes = Convert.FromBase64String(parts[2]);
        foreach (var index in new[] { 0, 12, bytes.Length - 1 }) // nonce, ciphertext, tag
        {
            var copy = (byte[])bytes.Clone();
            copy[index] ^= 0x01;

            var act = () => protector.Unprotect("p", "o", $"v1:{parts[1]}:{Convert.ToBase64String(copy)}");

            act.Should().Throw<SecretProtectionException>();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("v1:abcd1234")]
    [InlineData("v2:abcd1234:AAAA")]
    [InlineData("v1:abcd1234:not base64!")]
    [InlineData("v1:abcd1234:AAAA")]
    public void Malformed_value_fails(string value)
    {
        var protector = new SecretProtector(NewKey());

        var act = () => protector.Unprotect("p", "o", value);

        act.Should().Throw<SecretProtectionException>();
    }

    [Fact]
    public void Wrong_key_id_fails_without_decrypting()
    {
        var protector = new SecretProtector(NewKey());
        var value = protector.Protect("p", "o", "x");
        var forged = "v1:00000000:" + value.Split(':', 3)[2];

        var act = () => protector.Unprotect("p", "o", forged);

        act.Should().Throw<SecretProtectionException>().WithMessage("*key*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(33)]
    public void Key_must_be_32_bytes(int length)
    {
        var act = () => new SecretProtector(new byte[length]);

        act.Should().Throw<SecretProtectionException>().WithMessage("*32 bytes*");
    }

    [Fact]
    public void Format_is_v1_keyid_payload()
    {
        var key = NewKey();
        var protector = new SecretProtector(key);

        var value = protector.Protect("p", "o", "abc");

        var parts = value.Split(':');
        parts.Should().HaveCount(3);
        parts[0].Should().Be("v1");
        parts[1].Should().Be(Convert.ToHexString(SHA256.HashData(key))[..8].ToLowerInvariant()).And.Be(protector.KeyId);
        Convert.FromBase64String(parts[2]).Should().HaveCount(12 + 3 + 16);
    }

    [Fact]
    public void Associated_data_is_purpose_pipe_organization()
    {
        var key = NewKey();
        var value = new SecretProtector(key).Protect("git", "acme", "abc");
        var parts = value.Split(':', 3);
        var payload = Convert.FromBase64String(parts[2]);
        var plain = new byte[3];

        using var aes = new AesGcm(key, 16);
        aes.Decrypt(payload.AsSpan(0, 12), payload.AsSpan(12, 3), payload.AsSpan(15, 16), plain, "git|acme"u8);

        System.Text.Encoding.UTF8.GetString(plain).Should().Be("abc");
    }

    [Fact]
    public void FromEnvironment_is_null_when_unset_and_fails_explicitly_when_invalid()
    {
        SecretProtector.FromEnvironment(null).Should().BeNull();
        SecretProtector.FromEnvironment("  ").Should().BeNull();
        SecretProtector.FromEnvironment(Convert.ToBase64String(NewKey())).Should().NotBeNull();

        var notBase64 = () => SecretProtector.FromEnvironment("not base64!");
        var tooShort = () => SecretProtector.FromEnvironment(Convert.ToBase64String(new byte[16]));

        notBase64.Should().Throw<SecretProtectionException>().WithMessage("XRMD_SECRETS_KEY*base64*");
        tooShort.Should().Throw<SecretProtectionException>().WithMessage("XRMD_SECRETS_KEY*32 bytes*");
    }
}
