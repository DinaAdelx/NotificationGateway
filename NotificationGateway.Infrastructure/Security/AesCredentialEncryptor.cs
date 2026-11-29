using System.Security.Cryptography;
using System.Text;
using NotificationGateway.Application.Abstractions;

namespace NotificationGateway.Infrastructure.Security;

/// <summary>
/// Authenticated AES-256-GCM credential encryption.
/// Format: "v1:" + Base64(12-byte nonce || 16-byte tag || ciphertext).
/// Fails closed on tampered ciphertext or authentication tag mismatch.
/// </summary>
public class AesCredentialEncryptor : ICredentialEncryptor
{
    private const string VersionPrefix = "v1:";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly byte[] _key;

    public AesCredentialEncryptor(string base64Key)
    {
        if (string.IsNullOrWhiteSpace(base64Key))
            throw new ArgumentException("Encryption key must not be empty.", nameof(base64Key));

        _key = Convert.FromBase64String(base64Key);
        if (_key.Length != 32)
            throw new ArgumentException("AES-256-GCM encryption key must be exactly 32 bytes (256 bits).", nameof(base64Key));

        if (_key.All(b => b == 0))
            throw new ArgumentException("Encryption key must not be all zeros.", nameof(base64Key));
    }

    public string Encrypt(string plainText)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var cipherBytes = new byte[plainBytes.Length];

        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plainBytes, cipherBytes, tag);

        var combined = new byte[NonceSize + TagSize + cipherBytes.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, combined, NonceSize, TagSize);
        Buffer.BlockCopy(cipherBytes, 0, combined, NonceSize + TagSize, cipherBytes.Length);

        return VersionPrefix + Convert.ToBase64String(combined);
    }

    public string Decrypt(string cipherText)
    {
        if (string.IsNullOrWhiteSpace(cipherText) || !cipherText.StartsWith(VersionPrefix, StringComparison.Ordinal))
            throw new CryptographicException("Unsupported or unauthenticated credential ciphertext format.");

        var data = Convert.FromBase64String(cipherText[VersionPrefix.Length..]);
        if (data.Length < NonceSize + TagSize)
            throw new CryptographicException("Invalid credential ciphertext length.");

        var nonce = data.AsSpan(0, NonceSize);
        var tag = data.AsSpan(NonceSize, TagSize);
        var cipher = data.AsSpan(NonceSize + TagSize);
        var plainBytes = new byte[cipher.Length];

        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(nonce, cipher, tag, plainBytes);

        return Encoding.UTF8.GetString(plainBytes);
    }
}
