using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Flora;

/// Windows DPAPI key store: one file per AI service under %APPDATA%\Flora\keys, encrypted for
/// the current Windows user.
public sealed class DpapiKeyStore : IKeyStore
{
    private static readonly byte[] Entropy = "Flora.ai-key"u8.ToArray();
    private static readonly Regex ValidProviderIdRegex = new(@"^[a-zA-Z0-9._-]+$", RegexOptions.Compiled);
    private static string Folder => Path.Combine(Paths.Roaming, "keys");

    internal static string FileOf(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)
            || providerId == "."
            || providerId.Contains("..", StringComparison.Ordinal)
            || !ValidProviderIdRegex.IsMatch(providerId))
        {
            throw new ArgumentException("Invalid provider identifier.", nameof(providerId));
        }

        var folderFull = Path.GetFullPath(Folder);
        var folderPrefix = folderFull.EndsWith(Path.DirectorySeparatorChar)
            ? folderFull
            : folderFull + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(folderFull, providerId + ".key"));
        if (!fullPath.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Provider path escapes key directory.", nameof(providerId));
        return fullPath;
    }

    public string? Read(string providerId)
    {
        var path = FileOf(providerId);
        if (!File.Exists(path)) return null;
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
            var key = Encoding.UTF8.GetString(plain).Trim();
            return key.Length == 0 ? null : key;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            Log.Debug($"dpapi: key read failed ({ex.GetType().Name})");
            return null;
        }
    }

    public bool Save(string providerId, string key)
    {
        var path = FileOf(providerId);
        Directory.CreateDirectory(Folder);
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, encrypted);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public void Remove(string providerId)
    {
        var path = FileOf(providerId);
        try { File.Delete(path); } catch { }
    }
}
