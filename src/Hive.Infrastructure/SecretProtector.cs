using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Hive.Infrastructure;

/// <summary>AES-256-GCM envelope encryption. Master key comes from environment or a protected local file.</summary>
public sealed class SecretProtector
{
    private readonly byte[] _key;
    private readonly string _keyPath;
    public SecretProtector(string dataDirectory, ILogger<SecretProtector> logger)
    {
        Directory.CreateDirectory(dataDirectory);
        _keyPath = Path.Combine(dataDirectory, "master.key");
        var configured = Environment.GetEnvironmentVariable("HIVE_MASTER_KEY");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            _key = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(configured));
            logger.LogInformation("Vault master key loaded from HIVE_MASTER_KEY");
        }
        else
        {
            if (!File.Exists(_keyPath))
            {
                var generated = RandomNumberGenerator.GetBytes(32);
                File.WriteAllBytes(_keyPath, generated);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(_keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                logger.LogWarning("Generated a local vault master key at {Path}. Set HIVE_MASTER_KEY and back it up for production", _keyPath);
            }
            _key = File.ReadAllBytes(_keyPath);
            if (_key.Length != 32) throw new InvalidOperationException("Vault master key must be 32 bytes");
        }
    }

    public (string Ciphertext, string Nonce, string Tag) Encrypt(string plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, System.Text.Encoding.UTF8.GetBytes(plaintext), cipher, tag);
        return (Convert.ToBase64String(cipher), Convert.ToBase64String(nonce), Convert.ToBase64String(tag));
    }

    public string Decrypt(string ciphertext, string nonce, string tag)
    {
        var cipher = Convert.FromBase64String(ciphertext);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(Convert.FromBase64String(nonce), cipher, Convert.FromBase64String(tag), plain);
        return System.Text.Encoding.UTF8.GetString(plain);
    }
}
