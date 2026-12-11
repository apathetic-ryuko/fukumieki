using System;
using System.Security.Cryptography;
using System.Text;

namespace Fukumieki;

internal static class ApiTokenProtection
{
    private const byte FormatVersion = 1;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 600_000;
    private const int HeaderSize = 1 + SaltSize + NonceSize + TagSize;

    // Keep the salt prefix and key derivation parameters stable for format version 1.
    private static ReadOnlySpan<byte> ApplicationSalt => "Fukumieki.Desktop/ApiToken/v1"u8;

    public static string Encrypt(string token, string pin, ReadOnlySpan<byte> installationKey, string? providerId)
    {
        var plaintext = Encoding.UTF8.GetBytes(token);
        Span<byte> key = stackalloc byte[KeySize];

        try
        {
            var payload = new byte[HeaderSize + plaintext.Length];
            payload[0] = FormatVersion;
            var salt = payload.AsSpan(1, SaltSize);
            var nonce = payload.AsSpan(1 + SaltSize, NonceSize);
            var tag = payload.AsSpan(1 + SaltSize + NonceSize, TagSize);
            RandomNumberGenerator.Fill(salt);
            RandomNumberGenerator.Fill(nonce);
            DeriveKey(pin, installationKey, salt, key);

            using var cipher = new AesGcm(key, TagSize);
            cipher.Encrypt(nonce, plaintext, payload.AsSpan(HeaderSize), tag, ProviderData(providerId));
            return Convert.ToBase64String(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static string Decrypt(string encryptedToken, string pin, ReadOnlySpan<byte> installationKey, string? providerId)
    {
        var payload = Convert.FromBase64String(encryptedToken);
        if (payload.Length <= HeaderSize || payload[0] != FormatVersion)
        {
            throw new CryptographicException("Unsupported API token format.");
        }

        var plaintext = new byte[payload.Length - HeaderSize];
        Span<byte> key = stackalloc byte[KeySize];

        try
        {
            var salt = payload.AsSpan(1, SaltSize);
            var nonce = payload.AsSpan(1 + SaltSize, NonceSize);
            var tag = payload.AsSpan(1 + SaltSize + NonceSize, TagSize);
            DeriveKey(pin, installationKey, salt, key);

            using var cipher = new AesGcm(key, TagSize);
            cipher.Decrypt(nonce, payload.AsSpan(HeaderSize), tag, plaintext, ProviderData(providerId));
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] ProviderData(string? providerId) =>
        providerId is null ? [] : Encoding.UTF8.GetBytes(providerId);

    private static void DeriveKey(string pin, ReadOnlySpan<byte> installationKey, ReadOnlySpan<byte> randomSalt, Span<byte> key)
    {
        Span<byte> salt = stackalloc byte[ApplicationSalt.Length + SaltSize];
        ApplicationSalt.CopyTo(salt);
        randomSalt.CopyTo(salt[ApplicationSalt.Length..]);

        Span<byte> secret = stackalloc byte[KeySize + 4];
        installationKey.CopyTo(secret);
        Encoding.ASCII.GetBytes(pin, secret[KeySize..]);
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(secret, salt, key, Iterations, HashAlgorithmName.SHA256);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }
}
