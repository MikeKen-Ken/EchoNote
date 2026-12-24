// 同声传译 on the Mac: playback into the virtual microphone (BlackHole) and my speakers, the system
// microphone switched to it, the system's own voices, and the hold-to-talk key.
//
//   hy_out_open(uid|NULL, rate) -> handle|NULL   hy_out_push(h, int16*, frames)   hy_out_pending(h)   hy_out_close(h)
//   hy_virtual_mic_uid() -> uid|NULL (free with hy_free)
//   hy_default_input_uid() -> uid|NULL           hy_set_default_input(uid) -> OSStatus
//   hy_output_channels(uid) -> channels (0: no such output)
//   hy_tts_voices_json() -> [{"id","name","language","quality"}]
//   hy_tts_synthesize(text, voiceId|NULL, language, &frames) -> int16* at 24 kHz mono|NULL (free with hy_free)
//   hy_listen_permission() -> 1 allowed, 0 not    hy_listen_request() -> 1 allowed, 0 not
//   hy_key_watch_start(keycode, mask, callback(down, ctx), ctx) -> handle|NULL   hy_key_watch_set(h, keycode, mask)   hy_key_watch_stop(h)

import AVFoundation
import AudioToolbox
import CoreAudio
import CoreGraphics
import Foundation

// MARK: Playback

/// One output: an engine whose player is fed 16-bit mono PCM as it arrives, on the device with
/// `uid` (the default output when nil).
final class StreamOut {
    let engine = AVAudioEngine()
    let player = AVAudioPlayerNode()
    let format: AVAudioFormat
    private let lock = NSLock()
    private var queued = 0

    init?(uid: String?, rate: Double) {
        guard let f = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: rate, channels: 1, interleaved: false) else { return nil }
        format = f
        if let uid {
            guard var id = device(forUID: uid), let unit = engine.outputNode.audioUnit else { return nil }
            let st = AudioUnitSetProperty(unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0,
                                          &id, UInt32(MemoryLayout<AudioObjectID>.size))
            guard st == noErr else { return nil }
        }
        engine.attach(player)
        engine.connect(player, to: engine.mainMixerNode, format: format)
        engine.prepare()
        do { try engine.start() } catch { return nil }
        player.play()
    }

    func push(_ samples: UnsafePointer<Int16>, _ frames: Int) {
        guard frames > 0, let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(frames)) else { return }
        buffer.frameLength = AVAudioFrameCount(frames)
        let out = buffer.floatChannelData![0]
        for i in 0..<frames { out[i] = Float(samples[i]) / 32768 }
        lock.lock(); queued += 1; lock.unlock()
        player.scheduleBuffer(buffer, completionCallbackType: .dataPlayedBack) { [weak self] _ in
            guard let self else { return }
            self.lock.lock(); self.queued -= 1; self.lock.unlock()
        }
    }

    var pending: Int { lock.lock(); defer { lock.unlock() }; return queued }

    func close() {
        player.stop()
        engine.stop()
    }
}

@_cdecl("hy_out_open")
public func hy_out_open(_ uid: UnsafePointer<CChar>?, _ rate: Int32) -> UnsafeMutableRawPointer? {
    _ = halThread
    guard let out = StreamOut(uid: uid.map { String(cString: $0) }, rate: Double(rate)) else { return nil }
    return Unmanaged.passRetained(out).toOpaque()
}

@_cdecl("hy_out_push")
public func hy_out_push(_ h: UnsafeMutableRawPointer, _ samples: UnsafePointer<Int16>, _ frames: Int32) {
    Unmanaged<StreamOut>.fromOpaque(h).takeUnretainedValue().push(samples, Int(frames))
}

@_cdecl("hy_out_pending")
public func hy_out_pending(_ h: UnsafeMutableRawPointer) -> Int32 {
    Int32(Unmanaged<StreamOut>.fromOpaque(h).takeUnretainedValue().pending)
}

@_cdecl("hy_out_close")
public func hy_out_close(_ h: UnsafeMutableRawPointer) {
    let out = Unmanaged<StreamOut>.fromOpaque(h).takeRetainedValue()
    out.close()
}

// MARK: The virtual microphone and the system's default input

func outputChannels(_ device: AudioObjectID) -> Int {
    var addr = address(kAudioDevicePropertyStreamConfiguration, kAudioObjectPropertyScopeOutput)
    var size: UInt32 = 0
    guard AudioObjectGetPropertyDataSize(device, &addr, 0, nil, &size) == noErr, size > 0 else { return 0 }
    let raw = UnsafeMutableRawPointer.allocate(byteCount: Int(size), alignment: MemoryLayout<AudioBufferList>.alignment)
    defer { raw.deallocate() }
    guard AudioObjectGetPropertyData(device, &addr, 0, nil, &size, raw) == noErr else { return 0 }
    let list = UnsafeMutableAudioBufferListPointer(raw.assumingMemoryBound(to: AudioBufferList.self))
    return list.reduce(0) { $0 + Int($1.mNumberChannels) }
}

/// BlackHole (2ch first): what we play into it, meeting apps hear as a microphone.
@_cdecl("hy_virtual_mic_uid")
public func hy_virtual_mic_uid() -> UnsafeMutablePointer<CChar>? {
    _ = halThread
    let candidates = allDevices().compactMap { d -> (String, String)? in
        guard let name = stringProperty(d, kAudioObjectPropertyName), name.localizedCaseInsensitiveContains("BlackHole"),
              inputChannels(d) > 0, outputChannels(d) > 0,
              let uid = stringProperty(d, kAudioDevicePropertyDeviceUID) else { return nil }
        return (name, uid)
    }
    guard let pick = candidates.first(where: { $0.0.contains("2ch") }) ?? candidates.first else { return nil }
    return strdup(pick.1)
}

@_cdecl("hy_output_channels")
public func hy_output_channels(_ uid: UnsafePointer<CChar>) -> Int32 {
    guard let d = device(forUID: String(cString: uid)) else { return 0 }
    return Int32(outputChannels(d))
}

@_cdecl("hy_default_input_uid")
public func hy_default_input_uid() -> UnsafeMutablePointer<CChar>? {
    _ = halThread
    guard let d = defaultDevice(kAudioHardwarePropertyDefaultInputDevice),
          let uid = stringProperty(d, kAudioDevicePropertyDeviceUID) else { return nil }
    return strdup(uid)
}

@_cdecl("hy_set_default_input")
public func hy_set_default_input(_ uid: UnsafePointer<CChar>) -> Int32 {
    _ = halThread
    guard var d = device(forUID: String(cString: uid)) else { return -1 }
    var addr = address(kAudioHardwarePropertyDefaultInputDevice)
    return AudioObjectSetPropertyData(systemObject, &addr, 0, nil, UInt32(MemoryLayout<AudioObjectID>.size), &d)
}

// MARK: The system's own voices

@_cdecl("hy_tts_voices_json")
public func hy_tts_voices_json() -> UnsafeMutablePointer<CChar>? {
    let list: [[String: Any]] = AVSpeechSynthesisVoice.speechVoices().map { v in
        ["id": v.identifier, "name": v.name, "language": v.language, "quality": v.quality.rawValue]
    }
    guard let data = try? JSONSerialization.data(withJSONObject: list),
          let json = String(data: data, encoding: .utf8) else { return nil }
    return strdup(json)
}

/// The text spoken by the voice (or the language's default one), as 24 kHz mono 16-bit samples.
/// Blocks until done (up to a minute): never on the main thread, which delivers the buffers.
@_cdecl("hy_tts_synthesize")
public func hy_tts_synthesize(_ text: UnsafePointer<CChar>, _ voiceId: UnsafePointer<CChar>?, _ language: UnsafePointer<CChar>,
                              _ frames: UnsafeMutablePointer<Int32>) -> UnsafeMutablePointer<Int16>? {
    frames.pointee = 0
    let utterance = AVSpeechUtterance(string: String(cString: text))
    let voice = voiceId.flatMap { AVSpeechSynthesisVoice(identifier: String(cString: $0)) }
        ?? AVSpeechSynthesisVoice(language: String(cString: language))
    guard let voice else { return nil }
    utterance.voice = voice
    guard let target = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 24000, channels: 1, interleaved: true) else { return nil }

    var samples: [Int16] = []
    var converter: AVAudioConverter?
    var finished = false
    let stateLock = NSLock()
    let done = DispatchSemaphore(value: 0)
    // The synthesizer hands its buffers over on the main thread, always: the app's run loop must be
    // running, and this must not be called on it.
    let synth = AVSpeechSynthesizer()
    synth.write(utterance) { buffer in
        stateLock.lock()
        if finished {
            stateLock.unlock()
            return
        }
        guard let pcm = buffer as? AVAudioPCMBuffer, pcm.frameLength > 0 else {
            finished = true
            stateLock.unlock()
            done.signal()
            return
        }
        if converter == nil || converter!.inputFormat != pcm.format { converter = AVAudioConverter(from: pcm.format, to: target) }
        guard let converter else {
            stateLock.unlock()
            return
        }
        let capacity = AVAudioFrameCount(Double(pcm.frameLength) * 24000 / pcm.format.sampleRate) + 64
        guard let out = AVAudioPCMBuffer(pcmFormat: target, frameCapacity: capacity) else {
            stateLock.unlock()
            return
        }
        var given = false
        var error: NSError?
        converter.convert(to: out, error: &error) { _, status in
            if given { status.pointee = .noDataNow; return nil }
            given = true
            status.pointee = .haveData
            return pcm
        }
        if error == nil, let p = out.int16ChannelData?[0] {
            samples.append(contentsOf: UnsafeBufferPointer(start: p, count: Int(out.frameLength)))
        }
        stateLock.unlock()
    }
    let ok = done.wait(timeout: .now() + 60) == .success
    if !ok {
        stateLock.lock()
        finished = true
        stateLock.unlock()
        synth.stopSpeaking(at: .immediate)
    }
    withExtendedLifetime(synth) {}
    stateLock.lock()
    let collected = samples
    stateLock.unlock()
    guard ok, !collected.isEmpty, collected.count <= Int(Int32.max) else { return nil }
    let (byteCount, overflow) = collected.count.multipliedReportingOverflow(by: MemoryLayout<Int16>.size)
    guard !overflow, byteCount > 0 else { return nil }
    // hy_free releases with free(): malloc'd memory.
    guard let raw = malloc(byteCount)?.assumingMemoryBound(to: Int16.self) else { return nil }
    collected.withUnsafeBufferPointer { raw.update(from: $0.baseAddress!, count: collected.count) }
    frames.pointee = Int32(collected.count)
    return raw
}

// MARK: The hold-to-talk key

/// Reading keys outside the app is 输入监控 (Input Monitoring).
@_cdecl("hy_listen_permission")
public func hy_listen_permission() -> Int32 { CGPreflightListenEventAccess() ? 1 : 0 }

@_cdecl("hy_listen_request")
public func hy_listen_request() -> Int32 { CGRequestListenEventAccess() ? 1 : 0 }

public typealias HyKeyCallback = @convention(c) (Int32, UnsafeMutableRawPointer?) -> Void

/// A listen-only event tap on modifier changes, on its own thread: says when the key (a right-hand
/// modifier: its key code and device-dependent flag) goes down and comes back up.
final class KeyWatch {
    private let lock = NSLock()
    private var keycode: Int64
    private var mask: UInt64
    private let callback: HyKeyCallback
    private let ctx: UnsafeMutableRawPointer?
    private var tap: CFMachPort?
    private var source: CFRunLoopSource?
    private var loop: CFRunLoop?
    private var down = false
    private var stopped = false
    private var loopRunning = false
    private let ready = DispatchSemaphore(value: 0)
    private let exited = DispatchSemaphore(value: 0)

    init(keycode: Int64, mask: UInt64, callback: HyKeyCallback, ctx: UnsafeMutableRawPointer?) {
        self.keycode = keycode
        self.mask = mask
        self.callback = callback
        self.ctx = ctx
    }

    func start() -> Bool {
        let thread = Thread { [self] in
            let me = Unmanaged.passUnretained(self).toOpaque()
            let createdTap = CGEvent.tapCreate(
                tap: .cgSessionEventTap,
                place: .headInsertEventTap,
                options: .listenOnly,
                eventsOfInterest: CGEventMask(1 << CGEventType.flagsChanged.rawValue),
                callback: { _, type, event, refcon in
                    guard let refcon else { return Unmanaged.passUnretained(event) }
                    let watch = Unmanaged<KeyWatch>.fromOpaque(refcon).takeUnretainedValue()
                    watch.handle(type, event)
                    return Unmanaged.passUnretained(event)
                },
                userInfo: me
            )
            guard let createdTap, let createdSource = CFMachPortCreateRunLoopSource(nil, createdTap, 0) else {
                if let createdTap {
                    CFMachPortInvalidate(createdTap)
                }
                ready.signal()
                return
            }
            let currentLoop = CFRunLoopGetCurrent()
            lock.lock()
            let alreadyStopped = stopped
            if !alreadyStopped {
                tap = createdTap
                source = createdSource
                loop = currentLoop
                loopRunning = true
            }
            lock.unlock()
            if alreadyStopped {
                CFMachPortInvalidate(createdTap)
                ready.signal()
                return
            }
            CFRunLoopAddSource(currentLoop, createdSource, .commonModes)
            CGEvent.tapEnable(tap: createdTap, enable: true)
            ready.signal()
            CFRunLoopRun()

            // Tear down the tap and run loop source before signaling exit so no callback can run after stop().
            lock.lock()
            let cleanupTap = tap
            let cleanupSource = source
            let cleanupLoop = loop
            tap = nil
            source = nil
            loop = nil
            lock.unlock()
            if let cleanupTap {
                CGEvent.tapEnable(tap: cleanupTap, enable: false)
                CFMachPortInvalidate(cleanupTap)
            }
            if let cleanupLoop, let cleanupSource {
                CFRunLoopRemoveSource(cleanupLoop, cleanupSource, .commonModes)
            }
            exited.signal()
        }
        thread.name = "flora.keywatch"
        thread.start()
        ready.wait()
        lock.lock()
        let ok = loopRunning && !stopped
        lock.unlock()
        return ok
    }

    func set(keycode: Int64, mask: UInt64) {
        lock.lock()
        self.keycode = keycode
        self.mask = mask
        self.down = false
        lock.unlock()
    }

    func handle(_ type: CGEventType, _ event: CGEvent) {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            lock.lock()
            let currentTap = stopped ? nil : tap
            lock.unlock()
            if let currentTap { CGEvent.tapEnable(tap: currentTap, enable: true) }
            return
        }
        guard type == .flagsChanged else { return }
        let eventKeycode = event.getIntegerValueField(.keyboardEventKeycode)
        var shouldInvoke = false
        var newDown = false
        lock.lock()
        if !stopped && eventKeycode == keycode {
            let now = event.flags.rawValue & mask != 0
            if now != down {
                down = now
                newDown = now
                shouldInvoke = true
            }
        }
        lock.unlock()
        if shouldInvoke {
            callback(newDown ? 1 : 0, ctx)
        }
    }

    func stop() {
        lock.lock()
        if stopped {
            lock.unlock()
            return
        }
        stopped = true
        let currentTap = tap
        let currentSource = source
        let currentLoop = loop
        let waitForExit = loopRunning
        lock.unlock()

        if let currentTap {
            CGEvent.tapEnable(tap: currentTap, enable: false)
            CFMachPortInvalidate(currentTap)
        }
        if let currentLoop {
            if let currentSource {
                CFRunLoopRemoveSource(currentLoop, currentSource, .commonModes)
            }
            CFRunLoopStop(currentLoop)
        }
        if waitForExit {
            exited.wait()
        }

        lock.lock()
        let wasDown = down
        down = false
        lock.unlock()
        if wasDown {
            callback(0, ctx)
        }
    }
}

@_cdecl("hy_key_watch_start")
public func hy_key_watch_start(_ keycode: Int32, _ mask: UInt64, _ callback: HyKeyCallback,
                               _ ctx: UnsafeMutableRawPointer?) -> UnsafeMutableRawPointer? {
    let watch = KeyWatch(keycode: Int64(keycode), mask: mask, callback: callback, ctx: ctx)
    guard watch.start() else { return nil }
    return Unmanaged.passRetained(watch).toOpaque()
}

@_cdecl("hy_key_watch_set")
public func hy_key_watch_set(_ h: UnsafeMutableRawPointer, _ keycode: Int32, _ mask: UInt64) {
    let watch = Unmanaged<KeyWatch>.fromOpaque(h).takeUnretainedValue()
    watch.set(keycode: Int64(keycode), mask: mask)
}

@_cdecl("hy_key_watch_stop")
public func hy_key_watch_stop(_ h: UnsafeMutableRawPointer) {
    Unmanaged<KeyWatch>.fromOpaque(h).takeRetainedValue().stop()
}
