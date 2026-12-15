// The Mac's two ends of a meeting for Flora, behind a C ABI that .NET reaches by P/Invoke:
// what the Mac plays (a Core Audio process tap, macOS 14.2+) and a microphone (a HAL IOProc on the
// input device). Both mix every channel to mono here and hand .NET float frames at the device's
// own rate; .NET resamples to 16 kHz. Both follow the default device when it changes.
//
//   hy_tap_start(samples, event, ctx, &handle) -> OSStatus      hy_tap_stop(handle)
//   hy_mic_start(uid|NULL, samples, event, ctx, &handle) -> OSStatus   hy_mic_stop(handle)
//   hy_input_devices_json() -> char* (free with hy_free)
//   hy_mic_permission() -> 0 not asked yet, 1 restricted, 2 denied, 3 allowed
//   hy_mic_request() -> 1 allowed, 0 not (asks the user the first time, blocking until answered)
//   hy_input_device_stuck(uid|NULL) -> 1 stuck, 0 not, -1 no such device
//
// The first start of either asks macOS for permission (System Audio Recording / Microphone) and
// blocks until the user answers: never call it on the UI thread. The microphone is asked for
// before its device starts: started while the question is open, a device delivers nothing even
// once allowed, or fails with 'stop'. System Audio Recording has no public API to ask ahead.
import AVFoundation
import AudioToolbox
import CoreAudio
import Foundation

public typealias HySamples = @convention(c) (UnsafePointer<Float>?, Int32, Int32, UnsafeMutableRawPointer?) -> Void
public typealias HyEvent = @convention(c) (Int32, UnsafePointer<CChar>?, UnsafeMutableRawPointer?) -> Void

/// What hy_mic_start returns when the user has not allowed the microphone ('perm').
let permissionDenied: OSStatus = 0x7065_726d

/// What hy_mic_start returns when the device is stuck ('ghst'): see isStuck.
let deviceStuck: OSStatus = 0x6768_7374

/// Asks for the microphone if nobody has yet, waiting for the answer; true once it is allowed.
func microphoneAllowed() -> Bool {
    switch AVCaptureDevice.authorizationStatus(for: .audio) {
    case .authorized: return true
    case .notDetermined:
        let answered = DispatchSemaphore(value: 0)
        var allowed = false
        AVCaptureDevice.requestAccess(for: .audio) { allowed = $0; answered.signal() }
        answered.wait()
        return allowed
    default: return false
    }
}

/// Event codes for HyEvent: a debug line, the device was reopened (rate may change), capture failed,
/// capture failed because the device is stuck (isStuck).
enum HyEventCode: Int32 { case log = 0, reopened = 1, failed = 2, stuck = 3 }

struct Sink {
    let samples: HySamples
    let event: HyEvent
    let ctx: UnsafeMutableRawPointer?

    func emit(_ code: HyEventCode, _ message: String) {
        message.withCString { event(code.rawValue, $0, ctx) }
    }
}

let systemObject = AudioObjectID(kAudioObjectSystemObject)

func address(_ selector: AudioObjectPropertySelector,
             _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> AudioObjectPropertyAddress {
    AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: kAudioObjectPropertyElementMain)
}

/// HAL notifications on the HAL's own thread. A .NET host never runs the main CFRunLoop; without
/// this the HAL waits for it, so creating the tap's aggregate device stalls ~90 s and never starts.
let halThread: Void = {
    var runLoop: CFRunLoop? = nil
    var addr = address(kAudioHardwarePropertyRunLoop)
    _ = withUnsafePointer(to: &runLoop) {
        AudioObjectSetPropertyData(systemObject, &addr, 0, nil, UInt32(MemoryLayout<CFRunLoop?>.size), $0)
    }
}()

func defaultDevice(_ selector: AudioObjectPropertySelector) -> AudioObjectID? {
    var device = AudioObjectID(kAudioObjectUnknown)
    var size = UInt32(MemoryLayout<AudioObjectID>.size)
    var addr = address(selector)
    guard AudioObjectGetPropertyData(systemObject, &addr, 0, nil, &size, &device) == noErr,
          device != kAudioObjectUnknown else { return nil }
    return device
}

func stringProperty(_ device: AudioObjectID, _ selector: AudioObjectPropertySelector) -> String? {
    var value: Unmanaged<CFString>?
    var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
    var addr = address(selector)
    guard AudioObjectGetPropertyData(device, &addr, 0, nil, &size, &value) == noErr, let v = value else { return nil }
    return v.takeRetainedValue() as String
}

func device(forUID uid: String) -> AudioObjectID? {
    var cfUID = uid as CFString
    var device = AudioObjectID(kAudioObjectUnknown)
    var size = UInt32(MemoryLayout<AudioObjectID>.size)
    var addr = address(kAudioHardwarePropertyTranslateUIDToDevice)
    let st = withUnsafePointer(to: &cfUID) {
        AudioObjectGetPropertyData(systemObject, &addr, UInt32(MemoryLayout<CFString>.size), $0, &size, &device)
    }
    return st == noErr && device != kAudioObjectUnknown ? device : nil
}

func allDevices() -> [AudioObjectID] { objectList(systemObject, kAudioHardwarePropertyDevices) }

func inputChannels(_ device: AudioObjectID) -> Int {
    var addr = address(kAudioDevicePropertyStreamConfiguration, kAudioObjectPropertyScopeInput)
    var size: UInt32 = 0
    guard AudioObjectGetPropertyDataSize(device, &addr, 0, nil, &size) == noErr, size > 0 else { return 0 }
    let raw = UnsafeMutableRawPointer.allocate(byteCount: Int(size), alignment: MemoryLayout<AudioBufferList>.alignment)
    defer { raw.deallocate() }
    guard AudioObjectGetPropertyData(device, &addr, 0, nil, &size, raw) == noErr else { return 0 }
    let list = UnsafeMutableAudioBufferListPointer(raw.assumingMemoryBound(to: AudioBufferList.self))
    return list.reduce(0) { $0 + Int($1.mNumberChannels) }
}

func nominalRate(_ device: AudioObjectID) -> Double {
    var rate: Float64 = 0
    var size = UInt32(MemoryLayout<Float64>.size)
    var addr = address(kAudioDevicePropertyNominalSampleRate)
    return AudioObjectGetPropertyData(device, &addr, 0, nil, &size, &rate) == noErr ? rate : 0
}

func isAlive(_ device: AudioObjectID) -> Bool {
    var alive: UInt32 = 0
    var size = UInt32(MemoryLayout<UInt32>.size)
    var addr = address(kAudioDevicePropertyDeviceIsAlive)
    return AudioObjectGetPropertyData(device, &addr, 0, nil, &size, &alive) == noErr && alive != 0
}

/// An input device coreaudiod believes is running for a client that no longer exists: it reports
/// running somewhere while no other process is taking input at all. Starting it then waits ~10 s
/// and fails with 'stop', for every app (AVAudioEngine too), until coreaudiod restarts (`sudo
/// killall coreaudiod`, or a reboot). Seen after an input client went away mid-start.
/// Conservative: any other process taking input anywhere means not stuck.
func isStuck(_ device: AudioObjectID) -> Bool {
    var running: UInt32 = 0
    var size = UInt32(MemoryLayout<UInt32>.size)
    var addr = address(kAudioDevicePropertyDeviceIsRunningSomewhere)
    guard AudioObjectGetPropertyData(device, &addr, 0, nil, &size, &running) == noErr, running != 0 else { return false }
    let me = getpid()
    for process in objectList(systemObject, kAudioHardwarePropertyProcessObjectList) {
        var pid: pid_t = 0
        size = UInt32(MemoryLayout<pid_t>.size)
        addr = address(kAudioProcessPropertyPID)
        guard AudioObjectGetPropertyData(process, &addr, 0, nil, &size, &pid) == noErr, pid != me else { continue }
        var input: UInt32 = 0
        size = UInt32(MemoryLayout<UInt32>.size)
        addr = address(kAudioProcessPropertyIsRunningInput)
        if AudioObjectGetPropertyData(process, &addr, 0, nil, &size, &input) == noErr, input != 0 { return false }
    }
    return true
}

func objectList(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector) -> [AudioObjectID] {
    var addr = address(selector)
    var size: UInt32 = 0
    guard AudioObjectGetPropertyDataSize(object, &addr, 0, nil, &size) == noErr, size > 0 else { return [] }
    var ids = [AudioObjectID](repeating: 0, count: Int(size) / MemoryLayout<AudioObjectID>.size)
    guard AudioObjectGetPropertyData(object, &addr, 0, nil, &size, &ids) == noErr else { return [] }
    return ids
}

/// Every channel of every buffer (interleaved or not) averaged into one, in a reused buffer.
/// The HAL hands IOProcs Float32 for both the tap and input devices.
final class Mixer {
    private var buffer = UnsafeMutablePointer<Float>.allocate(capacity: 8192)
    private var capacity = 8192

    deinit { buffer.deallocate() }

    func mix(_ input: UnsafePointer<AudioBufferList>) -> (UnsafePointer<Float>, Int)? {
        let list = UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: input))
        var frames = 0
        var channels = 0
        for b in list where b.mData != nil && b.mNumberChannels > 0 {
            frames = max(frames, Int(b.mDataByteSize) / (4 * Int(b.mNumberChannels)))
            channels += Int(b.mNumberChannels)
        }
        guard frames > 0, channels > 0 else { return nil }
        if frames > capacity {
            buffer.deallocate()
            capacity = frames
            buffer = UnsafeMutablePointer<Float>.allocate(capacity: capacity)
        }
        buffer.initialize(repeating: 0, count: frames)
        for b in list {
            guard let data = b.mData, b.mNumberChannels > 0 else { continue }
            let ch = Int(b.mNumberChannels)
            let src = data.assumingMemoryBound(to: Float.self)
            let n = min(frames, Int(b.mDataByteSize) / (4 * ch))
            for f in 0..<n {
                var sum: Float = 0
                for c in 0..<ch { sum += src[f * ch + c] }
                buffer[f] += sum
            }
        }
        let scale = 1 / Float(channels)
        for f in 0..<frames { buffer[f] *= scale }
        return (UnsafePointer(buffer), frames)
    }
}

/// One IOProc running on one device, delivering mono frames on `io`.
final class Runner {
    let device: AudioObjectID
    private var proc: AudioDeviceIOProcID?
    private let io: DispatchQueue

    init(device: AudioObjectID, rate: Double, io: DispatchQueue, sink: Sink) throws {
        self.device = device
        self.io = io
        let mixer = Mixer()
        let r = Int32(rate)
        var st = AudioDeviceCreateIOProcIDWithBlock(&proc, device, io) { _, input, _, _, _ in
            if let (mono, frames) = mixer.mix(input) { sink.samples(mono, Int32(frames), r, sink.ctx) }
        }
        guard st == noErr else { throw HALError(st, "create IOProc") }
        st = AudioDeviceStart(device, proc)
        guard st == noErr else { stop(); throw HALError(st, "start device") }
    }

    func stop() {
        guard let p = proc else { return }
        AudioDeviceStop(device, p)
        AudioDeviceDestroyIOProcID(device, p)
        proc = nil
        // Let a block already queued finish before .NET lets go of its context.
        io.sync {}
    }
}

struct HALError: Error {
    let status: OSStatus
    let step: String
    init(_ status: OSStatus, _ step: String) { self.status = status; self.step = step }
}

/// Property listeners that are taken away together.
final class Listeners {
    private var installed: [(AudioObjectID, AudioObjectPropertyAddress, AudioObjectPropertyListenerBlock)] = []
    private let queue: DispatchQueue
    init(queue: DispatchQueue) { self.queue = queue }

    func add(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector, _ block: @escaping () -> Void) {
        var addr = address(selector)
        let listener: AudioObjectPropertyListenerBlock = { _, _ in block() }
        if AudioObjectAddPropertyListenerBlock(object, &addr, queue, listener) == noErr {
            installed.append((object, addr, listener))
        }
    }

    func removeAll() {
        for (object, addr, listener) in installed {
            var a = addr
            AudioObjectRemovePropertyListenerBlock(object, &a, queue, listener)
        }
        installed.removeAll()
    }
}

/// What the Mac plays: every process's output mixed to stereo by a private, unmuted global tap,
/// read through a private aggregate device clocked by the default output device. When the default
/// output changes (headphones plugged in) the aggregate is rebuilt on the new device.
final class SystemTap {
    private let sink: Sink
    private let control = DispatchQueue(label: "flora.tap.control")
    private let io = DispatchQueue(label: "flora.tap.io", qos: .userInteractive)
    private lazy var listeners = Listeners(queue: control)
    private var tap = AudioObjectID(kAudioObjectUnknown)
    private var tapUID = ""
    private var aggregate = AudioObjectID(kAudioObjectUnknown)
    private var runner: Runner?
    private var running = false

    init(sink: Sink) { self.sink = sink }

    func start() -> OSStatus {
        _ = halThread
        return control.sync {
            let desc = CATapDescription(stereoGlobalTapButExcludeProcesses: [])
            desc.uuid = UUID()
            desc.name = "Flora"
            desc.isPrivate = true
            desc.muteBehavior = .unmuted
            let st = AudioHardwareCreateProcessTap(desc, &tap)
            guard st == noErr else { sink.emit(.log, "tap: create failed \(st)"); return st }
            tapUID = desc.uuid.uuidString
            do { try open() } catch let e as HALError {
                sink.emit(.log, "tap: \(e.step) failed \(e.status)")
                closeAll()
                return e.status
            } catch { return -1 }
            running = true
            listeners.add(systemObject, kAudioHardwarePropertyDefaultOutputDevice) { [weak self] in self?.reopen() }
            return noErr
        }
    }

    private func open() throws {
        guard let output = defaultDevice(kAudioHardwarePropertyDefaultOutputDevice),
              let outputUID = stringProperty(output, kAudioDevicePropertyDeviceUID) else {
            throw HALError(OSStatus(kAudioHardwareBadDeviceError), "find output device")
        }
        let description: [String: Any] = [
            kAudioAggregateDeviceNameKey: "Flora",
            kAudioAggregateDeviceUIDKey: "flora.tap." + UUID().uuidString,
            kAudioAggregateDeviceMainSubDeviceKey: outputUID,
            kAudioAggregateDeviceIsPrivateKey: true,
            kAudioAggregateDeviceIsStackedKey: false,
            kAudioAggregateDeviceTapAutoStartKey: true,
            kAudioAggregateDeviceSubDeviceListKey: [[kAudioSubDeviceUIDKey: outputUID]],
            kAudioAggregateDeviceTapListKey: [[kAudioSubTapDriftCompensationKey: true, kAudioSubTapUIDKey: tapUID]],
        ]
        var st = AudioHardwareCreateAggregateDevice(description as CFDictionary, &aggregate)
        guard st == noErr else { throw HALError(st, "create aggregate") }
        var format = AudioStreamBasicDescription()
        var size = UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
        var addr = address(kAudioTapPropertyFormat)
        st = AudioObjectGetPropertyData(tap, &addr, 0, nil, &size, &format)
        guard st == noErr else { throw HALError(st, "read tap format") }
        let name = stringProperty(output, kAudioObjectPropertyName) ?? outputUID
        sink.emit(.log, "tap: \(Int(format.mSampleRate)) Hz \(format.mChannelsPerFrame) ch on \(name)")
        runner = try Runner(device: aggregate, rate: format.mSampleRate, io: io, sink: sink)
    }

    private func closeAggregate() {
        runner?.stop()
        runner = nil
        if aggregate != kAudioObjectUnknown { AudioHardwareDestroyAggregateDevice(aggregate) }
        aggregate = AudioObjectID(kAudioObjectUnknown)
    }

    private func closeAll() {
        closeAggregate()
        if tap != kAudioObjectUnknown { AudioHardwareDestroyProcessTap(tap) }
        tap = AudioObjectID(kAudioObjectUnknown)
    }

    /// On `control`: the default output changed.
    private func reopen() {
        guard running else { return }
        closeAggregate()
        do {
            try open()
            sink.emit(.reopened, "tap: reopened on the new output device")
        } catch let e as HALError {
            sink.emit(.failed, "tap: \(e.step) failed \(e.status)")
        } catch {}
    }

    func stop() {
        control.sync {
            running = false
            listeners.removeAll()
            closeAll()
        }
    }
}

/// A microphone: the one with `uid`, or the default input. Opened again when the default input
/// changes (when following it), when the device goes away (back to the default), and when the
/// chosen device comes back (a USB conference mic plugged in again).
final class MicCapture {
    private let uid: String?
    private let sink: Sink
    private let control = DispatchQueue(label: "flora.mic.control")
    private let io = DispatchQueue(label: "flora.mic.io", qos: .userInteractive)
    private lazy var listeners = Listeners(queue: control)
    private lazy var deviceListeners = Listeners(queue: control)
    private var runner: Runner?
    private var running = false
    private var tried = AudioObjectID(kAudioObjectUnknown)

    init(uid: String?, sink: Sink) { self.uid = uid; self.sink = sink }

    private func pick() -> AudioObjectID? {
        if let uid, let d = device(forUID: uid), isAlive(d), inputChannels(d) > 0 { return d }
        return defaultDevice(kAudioHardwarePropertyDefaultInputDevice)
    }

    func start() -> OSStatus {
        _ = halThread
        guard microphoneAllowed() else {
            sink.emit(.log, "mic: not allowed (\(AVCaptureDevice.authorizationStatus(for: .audio).rawValue))")
            return permissionDenied
        }
        return control.sync {
            do { try open() } catch let e as HALError {
                sink.emit(.log, "mic: \(e.step) failed \(e.status)")
                if tried != kAudioObjectUnknown, isStuck(tried) {
                    sink.emit(.log, "mic: the device is stuck in coreaudiod")
                    return deviceStuck
                }
                return e.status
            } catch { return -1 }
            running = true
            listeners.add(systemObject, kAudioHardwarePropertyDefaultInputDevice) { [weak self] in
                guard let self, self.runner?.device != self.pick() else { return }
                self.reopen()
            }
            listeners.add(systemObject, kAudioHardwarePropertyDevices) { [weak self] in
                guard let self, self.runner?.device != self.pick() else { return }
                self.reopen()
            }
            return noErr
        }
    }

    private func open() throws {
        guard let device = pick() else { throw HALError(OSStatus(kAudioHardwareBadDeviceError), "find input device") }
        tried = device
        let rate = nominalRate(device)
        let name = stringProperty(device, kAudioObjectPropertyName) ?? "?"
        sink.emit(.log, "mic: \(Int(rate)) Hz \(inputChannels(device)) ch on \(name)")
        runner = try Runner(device: device, rate: rate, io: io, sink: sink)
        deviceListeners.removeAll()
        deviceListeners.add(device, kAudioDevicePropertyDeviceIsAlive) { [weak self] in self?.reopen() }
        deviceListeners.add(device, kAudioDevicePropertyNominalSampleRate) { [weak self] in self?.reopen() }
    }

    /// On `control`.
    private func reopen() {
        guard running else { return }
        runner?.stop()
        runner = nil
        do {
            try open()
            sink.emit(.reopened, "mic: reopened")
        } catch let e as HALError {
            if tried != kAudioObjectUnknown, isStuck(tried) {
                sink.emit(.stuck, "mic: \(e.step) failed \(e.status), the device is stuck in coreaudiod")
            } else {
                sink.emit(.failed, "mic: \(e.step) failed \(e.status)")
            }
        } catch {}
    }

    func stop() {
        control.sync {
            running = false
            listeners.removeAll()
            deviceListeners.removeAll()
            runner?.stop()
            runner = nil
        }
    }
}

// MARK: - C ABI

@_cdecl("hy_tap_start")
public func hy_tap_start(_ samples: HySamples, _ event: HyEvent, _ ctx: UnsafeMutableRawPointer?,
                         _ handle: UnsafeMutablePointer<UnsafeMutableRawPointer?>) -> Int32 {
    let tap = SystemTap(sink: Sink(samples: samples, event: event, ctx: ctx))
    let st = tap.start()
    handle.pointee = st == noErr ? Unmanaged.passRetained(tap).toOpaque() : nil
    return st
}

@_cdecl("hy_tap_stop")
public func hy_tap_stop(_ handle: UnsafeMutableRawPointer?) {
    guard let handle else { return }
    Unmanaged<SystemTap>.fromOpaque(handle).takeRetainedValue().stop()
}

@_cdecl("hy_mic_start")
public func hy_mic_start(_ uid: UnsafePointer<CChar>?, _ samples: HySamples, _ event: HyEvent,
                         _ ctx: UnsafeMutableRawPointer?, _ handle: UnsafeMutablePointer<UnsafeMutableRawPointer?>) -> Int32 {
    let mic = MicCapture(uid: uid.map { String(cString: $0) }, sink: Sink(samples: samples, event: event, ctx: ctx))
    let st = mic.start()
    handle.pointee = st == noErr ? Unmanaged.passRetained(mic).toOpaque() : nil
    return st
}

@_cdecl("hy_mic_stop")
public func hy_mic_stop(_ handle: UnsafeMutableRawPointer?) {
    guard let handle else { return }
    Unmanaged<MicCapture>.fromOpaque(handle).takeRetainedValue().stop()
}

/// Microphones as JSON: [{"id": uid, "name": name, "isDefault": bool}].
@_cdecl("hy_input_devices_json")
public func hy_input_devices_json() -> UnsafeMutablePointer<CChar>? {
    let current = defaultDevice(kAudioHardwarePropertyDefaultInputDevice)
    let list: [[String: Any]] = allDevices().compactMap { d in
        guard inputChannels(d) > 0, let uid = stringProperty(d, kAudioDevicePropertyDeviceUID) else { return nil }
        return ["id": uid, "name": stringProperty(d, kAudioObjectPropertyName) ?? uid, "isDefault": d == current]
    }
    guard let data = try? JSONSerialization.data(withJSONObject: list),
          let json = String(data: data, encoding: .utf8) else { return nil }
    return strdup(json)
}

@_cdecl("hy_mic_permission")
public func hy_mic_permission() -> Int32 { Int32(AVCaptureDevice.authorizationStatus(for: .audio).rawValue) }

@_cdecl("hy_mic_request")
public func hy_mic_request() -> Int32 { microphoneAllowed() ? 1 : 0 }

@_cdecl("hy_input_device_stuck")
public func hy_input_device_stuck(_ uid: UnsafePointer<CChar>?) -> Int32 {
    let d = uid.map { device(forUID: String(cString: $0)) } ?? defaultDevice(kAudioHardwarePropertyDefaultInputDevice)
    guard let d else { return -1 }
    return isStuck(d) ? 1 : 0
}

@_cdecl("hy_free")
public func hy_free(_ p: UnsafeMutableRawPointer?) { free(p) }
