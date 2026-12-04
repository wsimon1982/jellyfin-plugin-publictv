using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>
/// Encrypts credentials (AES-256-GCM). The key is stored separately from the plugin XML in
/// config/plugins/configurations/PublicTv/secret.key (mode 600, survives plugin updates).
/// Goal: no plain-text credentials in config XML, UI and logs (not a protection against full access to /config).
/// </summary>
public class SecretProtector
{
    private const string Prefix = "ptv1:";
    private readonly string _keyPath;
    private readonly object _lock = new();
    private byte[]? _key;

    public SecretProtector(IApplicationPaths paths)
    {
        _keyPath = Path.Combine(paths.PluginConfigurationsPath, "PublicTv", "secret.key");
    }

    /// <summary>Encrypts a text (empty stays empty).</summary>
    /// <param name="plain">Klartext.</param>
    /// <returns>Chiffrat.</returns>
    public string Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain))
        {
            return string.Empty;
        }

        var key = GetKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plain);
        var cipher = new byte[data.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, data, cipher, tag);
        }

        return Prefix + Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
    }

    /// <summary>Decrypts; empty on error.</summary>
    /// <param name="protectedText">Chiffrat.</param>
    /// <returns>Klartext.</returns>
    public string Unprotect(string? protectedText)
    {
        if (string.IsNullOrEmpty(protectedText) || !protectedText.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        try
        {
            var raw = Convert.FromBase64String(protectedText[Prefix.Length..]);
            var nonce = raw.AsSpan(0, 12);
            var tag = raw.AsSpan(12, 16);
            var cipher = raw.AsSpan(28);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(GetKey(), 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return string.Empty;
        }
    }

    /// <summary>URL-safe token (segment URLs must not show credentials in plain text).</summary>
    /// <param name="plain">Klartext.</param>
    /// <returns>Token.</returns>
    public string ProtectToken(string plain)
        => Protect(plain)[Prefix.Length..].Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>Reads a token back.</summary>
    /// <param name="token">Token.</param>
    /// <returns>Klartext oder leer.</returns>
    public string UnprotectToken(string token)
    {
        var b = token.Replace('-', '+').Replace('_', '/');
        b = b.PadRight(b.Length + ((4 - (b.Length % 4)) % 4), '=');
        return Unprotect(Prefix + b);
    }

    private byte[] GetKey()
    {
        lock (_lock)
        {
            if (_key is not null)
            {
                return _key;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_keyPath)!);
            if (File.Exists(_keyPath))
            {
                var k = File.ReadAllBytes(_keyPath);
                if (k.Length == 32)
                {
                    _key = k;
                    return k;
                }
            }

            var key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(_keyPath, key);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            _key = key;
            return key;
        }
    }
}
