using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Filer.Host.Config;

/// <summary>
/// Encrypts and decrypts sensitive configuration fields (such as credentials or auth tokens)
/// before they are written to local disk.
/// </summary>
public interface ISecretProtector
{
    string Scheme { get; }
    string Protect(string plaintext);
    string Unprotect(string protectedValue);
}

/// <summary>
/// Protects secrets using Windows DPAPI (<see cref="ProtectedData"/>) scoped to <see cref="DataProtectionScope.CurrentUser"/>.
/// </summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private const string Prefix = "dpapi:v1:";
    private static readonly byte[] DefaultEntropy = Encoding.UTF8.GetBytes("Filer.AppConfig.Secret.v1");

    public static DpapiSecretProtector Instance { get; } = new();

    private readonly byte[] _entropy;

    public DpapiSecretProtector(byte[]? entropy = null)
    {
        _entropy = entropy is { Length: > 0 } ? (byte[])entropy.Clone() : DefaultEntropy;
    }

    public string Scheme => "dpapi:v1";

    [SupportedOSPlatform("windows")]
    public string Protect(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI (ProtectedData) is only supported on Windows.");
        }

        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var cipherBytes = ProtectedData.Protect(plainBytes, _entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(cipherBytes);
    }

    [SupportedOSPlatform("windows")]
    public string Unprotect(string protectedValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedValue);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI (ProtectedData) is only supported on Windows.");
        }

        if (!protectedValue.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new CryptographicException($"Protected payload does not start with expected prefix '{Prefix}'.");
        }

        var cipherBytes = Convert.FromBase64String(protectedValue[Prefix.Length..]);
        var plainBytes = ProtectedData.Unprotect(cipherBytes, _entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plainBytes);
    }
}

/// <summary>
/// Cross-platform AES-256-GCM secret protector used on non-Windows hosts (e.g., Linux CI/test runs)
/// when Windows DPAPI is unavailable.
/// </summary>
public sealed class AesGcmFallbackSecretProtector : ISecretProtector
{
    private const string Prefix = "aesgcm:v1:";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static AesGcmFallbackSecretProtector Instance { get; } = new();

    private readonly byte[] _key;

    public AesGcmFallbackSecretProtector(byte[]? key = null)
    {
        if (key is not null)
        {
            if (key.Length != 32)
            {
                throw new ArgumentException("AES-256 key must be 32 bytes.", nameof(key));
            }

            _key = (byte[])key.Clone();
        }
        else
        {
            var material = $"{Environment.MachineName}|{Environment.UserName}|{Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)}|Filer.AppConfig.Fallback.v1";
            _key = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        }
    }

    public string Scheme => "aesgcm:v1";

    public string Protect(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plainBytes, cipherBytes, tag);

        var combined = new byte[NonceSize + TagSize + cipherBytes.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, combined, NonceSize, TagSize);
        Buffer.BlockCopy(cipherBytes, 0, combined, NonceSize + TagSize, cipherBytes.Length);

        return Prefix + Convert.ToBase64String(combined);
    }

    public string Unprotect(string protectedValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedValue);

        if (!protectedValue.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new CryptographicException($"Protected payload does not start with expected prefix '{Prefix}'.");
        }

        var combined = Convert.FromBase64String(protectedValue[Prefix.Length..]);
        if (combined.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("Protected payload is truncated.");
        }

        var nonce = combined.AsSpan(0, NonceSize);
        var tag = combined.AsSpan(NonceSize, TagSize);
        var cipherBytes = combined.AsSpan(NonceSize + TagSize);
        var plainBytes = new byte[cipherBytes.Length];

        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(nonce, cipherBytes, tag, plainBytes);

        return Encoding.UTF8.GetString(plainBytes);
    }
}

public static class SecretProtectorFactory
{
    public static ISecretProtector CreateDefault()
    {
        return OperatingSystem.IsWindows()
            ? DpapiSecretProtector.Instance
            : AesGcmFallbackSecretProtector.Instance;
    }
}
