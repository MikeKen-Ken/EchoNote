namespace Flora;

/// macOS key store: one generic password per AI service in the user's login Keychain, under
/// `service` (the app's bundle id), readable only on this Mac. The Mac's DpapiKeyStore.
public sealed class KeychainKeyStore(string service = KeychainKeyStore.DefaultService) : IKeyStore
{
    public const string DefaultService = "app.echonote.desktop";

    public string Service { get; } = service;

    public string? Read(string providerId)
    {
        var key = MacNative.TakeString(MacNative.hy_key_read(Service, providerId))?.Trim();
        return string.IsNullOrEmpty(key) ? null : key;
    }

    public bool Save(string providerId, string key)
    {
        var status = MacNative.hy_key_save(Service, providerId, key);
        if (status != 0) Log.Debug($"keychain: save failed {MacNative.Status(status)}");
        return status == 0;
    }

    public void Remove(string providerId)
    {
        var status = MacNative.hy_key_remove(Service, providerId);
        if (status != 0) Log.Debug($"keychain: remove failed {MacNative.Status(status)}");
    }
}
