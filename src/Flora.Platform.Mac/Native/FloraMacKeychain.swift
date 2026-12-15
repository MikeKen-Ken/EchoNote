// AI service keys in the user's login Keychain, one generic password per service id, readable only
// on this Mac (never synced to iCloud Keychain). C ABI for .NET:
//   hy_key_save(service, account, value) -> OSStatus
//   hy_key_read(service, account) -> char* or NULL (free with hy_free)
//   hy_key_remove(service, account) -> OSStatus (errSecItemNotFound counts as done)
//
// The login (file-based) keychain rather than the data protection one: that needs a
// keychain-access-groups entitlement and so a team-signed build. Each item's access list names the
// app that wrote it, so an ad-hoc signed build that is rebuilt is asked for the login password again.
import Foundation
import Security

private func query(_ service: UnsafePointer<CChar>, _ account: UnsafePointer<CChar>) -> [String: Any] {
    [
        kSecClass as String: kSecClassGenericPassword,
        kSecAttrService as String: String(cString: service),
        kSecAttrAccount as String: String(cString: account),
    ]
}

@_cdecl("hy_key_save")
public func hy_key_save(_ service: UnsafePointer<CChar>, _ account: UnsafePointer<CChar>,
                        _ value: UnsafePointer<CChar>) -> Int32 {
    let data = Data(String(cString: value).utf8)
    let base = query(service, account)
    var st = SecItemUpdate(base as CFDictionary, [kSecValueData as String: data] as CFDictionary)
    if st == errSecItemNotFound {
        var add = base
        add[kSecValueData as String] = data
        add[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        add[kSecAttrLabel as String] = "拾声 · EchoNote · " + String(cString: account)
        st = SecItemAdd(add as CFDictionary, nil)
    }
    return st
}

@_cdecl("hy_key_read")
public func hy_key_read(_ service: UnsafePointer<CChar>, _ account: UnsafePointer<CChar>) -> UnsafeMutablePointer<CChar>? {
    var q = query(service, account)
    q[kSecReturnData as String] = true
    q[kSecMatchLimit as String] = kSecMatchLimitOne
    var result: CFTypeRef?
    guard SecItemCopyMatching(q as CFDictionary, &result) == errSecSuccess,
          let data = result as? Data, let text = String(data: data, encoding: .utf8) else { return nil }
    return strdup(text)
}

@_cdecl("hy_key_remove")
public func hy_key_remove(_ service: UnsafePointer<CChar>, _ account: UnsafePointer<CChar>) -> Int32 {
    let st = SecItemDelete(query(service, account) as CFDictionary)
    return st == errSecItemNotFound ? errSecSuccess : st
}
