using System.Security.Cryptography;
using System.Text;

namespace LocalMediaManager.Bridge;

/// <summary>
/// Protects remote credentials at rest without putting them in SQLite plaintext.
/// The key lives beside the database with owner-only permissions; the encrypted
/// payload is versioned so a future key rotation can migrate it explicitly.
/// </summary>
public sealed class RemoteSecretProtector(string databasePath)
{
    private readonly object sync = new();
    private readonly string keyPath = Path.Combine(
        Path.GetDirectoryName(Path.GetFullPath(databasePath)) ?? AppContext.BaseDirectory,
        "remote-secrets.key");

    public string Protect(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        byte[] key = ReadOrCreateKey();
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plain = Encoding.UTF8.GetBytes(value);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[16];
        using var aes = new AesGcm(key, tagSizeInBytes: 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return $"v1.{Convert.ToBase64String(nonce)}.{Convert.ToBase64String(cipher)}.{Convert.ToBase64String(tag)}";
    }

    public string Unprotect(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return "";
        string[] parts = payload.Split('.');
        if (parts.Length != 4 || parts[0] != "v1") throw new CryptographicException("远程凭据格式无效。");
        byte[] nonce = Convert.FromBase64String(parts[1]);
        byte[] cipher = Convert.FromBase64String(parts[2]);
        byte[] tag = Convert.FromBase64String(parts[3]);
        byte[] plain = new byte[cipher.Length];
        using var aes = new AesGcm(ReadOrCreateKey(), tagSizeInBytes: 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }

    private byte[] ReadOrCreateKey()
    {
        lock (sync) {
            if (File.Exists(keyPath)) {
                byte[] existing = File.ReadAllBytes(keyPath);
                if (existing.Length == 32) return existing;
                throw new CryptographicException("远程凭据密钥文件损坏，已拒绝读取。");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
            byte[] key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(keyPath, key);
            if (!OperatingSystem.IsWindows()) {
                try { File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            return key;
        }
    }
}
