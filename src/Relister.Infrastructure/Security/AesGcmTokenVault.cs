using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Relister.Application.Abstractions;

namespace Relister.Infrastructure.Security;

public sealed class TokenVaultOptions
{
    public const string SectionName = "TokenVault";
    public int CurrentKeyVersion { get; set; } = 1;

    /// <summary>
    /// Base64-encoded 32-byte key for local development or Key-Vault-injected master keys.
    /// Map version -> base64 key to support zero-downtime key rotation.
    /// </summary>
    public Dictionary<int, string> Keys { get; set; } = new();
}

/// <summary>
/// AES-256-GCM envelope token vault supporting KeyVersion rotation.
/// Never logs plaintext or ciphertext tokens.
/// </summary>
public sealed class AesGcmTokenVault : ITokenVault
{
    private readonly TokenVaultOptions _options;
    private readonly Dictionary<int, byte[]> _keyCache = new();

    public AesGcmTokenVault(IOptions<TokenVaultOptions> options)
    {
        _options = options.Value;
        foreach (var (version, base64) in _options.Keys)
        {
            var raw = Convert.FromBase64String(base64);
            if (raw.Length != 32)
            {
                throw new InvalidOperationException($"TokenVault key version {version} must be exactly 32 bytes (256-bit).");
            }

            _keyCache[version] = raw;
        }
    }

    public int CurrentKeyVersion => _options.CurrentKeyVersion;

    public ProtectedSecret Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            throw new ArgumentException("Token plaintext cannot be empty.", nameof(plaintext));
        }

        if (!_keyCache.TryGetValue(CurrentKeyVersion, out var masterKey))
        {
            throw new InvalidOperationException($"No TokenVault key configured for KeyVersion {CurrentKeyVersion}.");
        }

        // Per-record 256-bit Data Encryption Key (DEK) wrapped by the master Key Encryption Key (KEK)
        var dek = RandomNumberGenerator.GetBytes(32);
        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);

        var dataNonce = RandomNumberGenerator.GetBytes(12);
        var dataCipher = new byte[plaintextBytes.Length];
        var dataTag = new byte[16];
        using (var aesData = new AesGcm(dek, 16))
        {
            aesData.Encrypt(dataNonce, plaintextBytes, dataCipher, dataTag);
        }

        var wrapNonce = RandomNumberGenerator.GetBytes(12);
        var wrappedDek = new byte[dek.Length];
        var wrapTag = new byte[16];
        using (var aesWrap = new AesGcm(masterKey, 16))
        {
            aesWrap.Encrypt(wrapNonce, dek, wrappedDek, wrapTag);
        }

        Array.Clear(dek);
        Array.Clear(plaintextBytes);

        // Format: v1|wrapNonce|wrapTag|wrappedDek|dataNonce|dataTag|dataCipher
        var payload = string.Join(
            ".",
            Convert.ToBase64String(wrapNonce),
            Convert.ToBase64String(wrapTag),
            Convert.ToBase64String(wrappedDek),
            Convert.ToBase64String(dataNonce),
            Convert.ToBase64String(dataTag),
            Convert.ToBase64String(dataCipher));

        return new ProtectedSecret(payload, CurrentKeyVersion);
    }

    public string Unprotect(string ciphertext, int keyVersion)
    {
        if (!_keyCache.TryGetValue(keyVersion, out var masterKey))
        {
            throw new InvalidOperationException($"No TokenVault key configured for KeyVersion {keyVersion}.");
        }

        var parts = ciphertext.Split('.');
        if (parts.Length != 6)
        {
            throw new CryptographicException("Malformed encrypted token payload.");
        }

        var wrapNonce = Convert.FromBase64String(parts[0]);
        var wrapTag = Convert.FromBase64String(parts[1]);
        var wrappedDek = Convert.FromBase64String(parts[2]);
        var dataNonce = Convert.FromBase64String(parts[3]);
        var dataTag = Convert.FromBase64String(parts[4]);
        var dataCipher = Convert.FromBase64String(parts[5]);

        var dek = new byte[wrappedDek.Length];
        using (var aesWrap = new AesGcm(masterKey, 16))
        {
            aesWrap.Decrypt(wrapNonce, wrappedDek, wrapTag, dek);
        }

        var plaintextBytes = new byte[dataCipher.Length];
        try
        {
            using var aesData = new AesGcm(dek, 16);
            aesData.Decrypt(dataNonce, dataCipher, dataTag, plaintextBytes);
            return Encoding.UTF8.GetString(plaintextBytes);
        }
        finally
        {
            Array.Clear(dek);
            Array.Clear(plaintextBytes);
        }
    }
}
