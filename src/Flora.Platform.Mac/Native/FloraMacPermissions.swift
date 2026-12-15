import CoreGraphics
import Foundation

// System Audio Recording has no public API to ask whether it is allowed: the first tap simply waits
// for the user's answer, and a refused tap is silent. TCC's own functions answer and ask directly;
// they are private, so they are looked up at run time and missing ones read as "unknown".

private let tcc = dlopen("/System/Library/PrivateFrameworks/TCC.framework/Versions/A/TCC", RTLD_NOW)
private let audioCapture = "kTCCServiceAudioCapture" as CFString

private typealias Preflight = @convention(c) (CFString, CFDictionary?) -> Int32
private typealias Request = @convention(c) (CFString, CFDictionary?, @escaping @convention(block) (Bool) -> Void) -> Void

/// System Audio Recording: 0 allowed, 1 denied, 2 not asked yet, -1 unknown.
@_cdecl("hy_audio_capture_permission")
public func hy_audio_capture_permission() -> Int32 {
    guard let tcc, let sym = dlsym(tcc, "TCCAccessPreflight") else { return -1 }
    return unsafeBitCast(sym, to: Preflight.self)(audioCapture, nil)
}

/// Asks for System Audio Recording (the system prompt, once) and waits for the answer: 1 allowed,
/// 0 not, -1 unknown. Blocks: never call it on the UI thread.
@_cdecl("hy_audio_capture_request")
public func hy_audio_capture_request() -> Int32 {
    guard let tcc, let sym = dlsym(tcc, "TCCAccessRequest") else { return -1 }
    let done = DispatchSemaphore(value: 0)
    var granted = false
    unsafeBitCast(sym, to: Request.self)(audioCapture, nil) { ok in
        granted = ok
        done.signal()
    }
    done.wait()
    return granted ? 1 : 0
}

/// Screen Recording, for 截取画面: 1 allowed, 0 not (yet).
@_cdecl("hy_screen_capture_allowed")
public func hy_screen_capture_allowed() -> Int32 { CGPreflightScreenCaptureAccess() ? 1 : 0 }

/// Asks for Screen Recording: the system's prompt the first time, after that only the answer.
@_cdecl("hy_screen_capture_request")
public func hy_screen_capture_request() -> Int32 { CGRequestScreenCaptureAccess() ? 1 : 0 }
