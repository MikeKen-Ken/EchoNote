using System.Security.Cryptography;
using System.Text;

namespace Flora;

/// Windows DPAPI key store: one file per AI service under %APPDATA%\Flora\keys, encrypted for
/// the current Windows user.
public sealed class DpapiKeyStore : IKeyStore
{
    private static readonly byte[] Entropy = "Flora.ai-key"u8.ToArray();
    private static string Folder => Path.Combine(Paths.Roaming, "keys");
    private static string FileOf(string providerId) => Path.Combine(Folder, providerId + ".key");

    public string? Read(string providerId)
    {
        var path = FileOf(providerId);
        if (!File.Exists(path)) return null;
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
        var key = Encoding.UTF8.GetString(plain).Trim();
        return key.Length == 0 ? null : key;
    }

    public bool Save(string providerId, string key)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(FileOf(providerId), ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser));
        return true;
    }

    public void Remove(string providerId)
    {
        try { File.Delete(FileOf(providerId)); } catch { }
    }
}
