import CoreAudio
import Foundation

// Which apps are recording from a microphone right now: Core Audio's process objects (macOS 14.2+),
// the Mac's counterpart of Windows' microphone privacy bookkeeping. No permission needed.

private func processNumber(_ obj: AudioObjectID, _ selector: AudioObjectPropertySelector) -> Int32? {
    var address = AudioObjectPropertyAddress(mSelector: selector, mScope: kAudioObjectPropertyScopeGlobal,
                                             mElement: kAudioObjectPropertyElementMain)
    var value: Int32 = 0
    var size = UInt32(MemoryLayout<Int32>.size)
    return AudioObjectGetPropertyData(obj, &address, 0, nil, &size, &value) == noErr ? value : nil
}

private func processBundle(_ obj: AudioObjectID) -> String? {
    var address = AudioObjectPropertyAddress(mSelector: kAudioProcessPropertyBundleID, mScope: kAudioObjectPropertyScopeGlobal,
                                             mElement: kAudioObjectPropertyElementMain)
    var value: Unmanaged<CFString>?
    var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
    guard AudioObjectGetPropertyData(obj, &address, 0, nil, &size, &value) == noErr, let v = value else { return nil }
    return v.takeRetainedValue() as String
}

/// The bundle IDs of the processes taking microphone input now (helpers included, this app left
/// out), one per line. Freed with hy_free; NULL when the system can't say.
@_cdecl("hy_mic_users")
public func hy_mic_users() -> UnsafeMutablePointer<CChar>? {
    var address = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyProcessObjectList,
                                             mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
    let system = AudioObjectID(kAudioObjectSystemObject)
    var size: UInt32 = 0
    guard AudioObjectGetPropertyDataSize(system, &address, 0, nil, &size) == noErr else { return nil }
    var ids = [AudioObjectID](repeating: 0, count: Int(size) / MemoryLayout<AudioObjectID>.size)
    guard AudioObjectGetPropertyData(system, &address, 0, nil, &size, &ids) == noErr else { return nil }
    let me = getpid()
    var users: [String] = []
    for id in ids {
        guard let input = processNumber(id, kAudioProcessPropertyIsRunningInput), input != 0 else { continue }
        if processNumber(id, kAudioProcessPropertyPID) == me { continue }
        if let bundle = processBundle(id), !bundle.isEmpty { users.append(bundle) }
    }
    return strdup(users.joined(separator: "\n"))
}
