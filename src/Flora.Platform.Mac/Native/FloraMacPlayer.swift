import AVFoundation

// Replay of a meeting's local recording (.m4a or .wav) in the meeting records: AVAudioPlayer plays
// to the default output, seeks and reports its place. One handle per loaded file; all calls come
// from the UI thread.

private func player(_ p: UnsafeMutableRawPointer) -> AVAudioPlayer {
    Unmanaged<AVAudioPlayer>.fromOpaque(p).takeUnretainedValue()
}

/// A player for the file at `path`, or nil when it can't be read.
@_cdecl("hy_player_open")
public func hy_player_open(_ path: UnsafePointer<CChar>) -> UnsafeMutableRawPointer? {
    let url = URL(fileURLWithPath: String(cString: path))
    guard let p = try? AVAudioPlayer(contentsOf: url) else { return nil }
    p.enableRate = true
    p.prepareToPlay()
    return Unmanaged.passRetained(p).toOpaque()
}

@_cdecl("hy_player_close")
public func hy_player_close(_ p: UnsafeMutableRawPointer) {
    let it = Unmanaged<AVAudioPlayer>.fromOpaque(p)
    it.takeUnretainedValue().stop()
    it.release()
}

@_cdecl("hy_player_play")
public func hy_player_play(_ p: UnsafeMutableRawPointer) -> Int32 { player(p).play() ? 1 : 0 }

@_cdecl("hy_player_pause")
public func hy_player_pause(_ p: UnsafeMutableRawPointer) { player(p).pause() }

@_cdecl("hy_player_is_playing")
public func hy_player_is_playing(_ p: UnsafeMutableRawPointer) -> Int32 { player(p).isPlaying ? 1 : 0 }

@_cdecl("hy_player_position")
public func hy_player_position(_ p: UnsafeMutableRawPointer) -> Double { player(p).currentTime }

@_cdecl("hy_player_duration")
public func hy_player_duration(_ p: UnsafeMutableRawPointer) -> Double { player(p).duration }

@_cdecl("hy_player_seek")
public func hy_player_seek(_ p: UnsafeMutableRawPointer, _ seconds: Double) { player(p).currentTime = seconds }

@_cdecl("hy_player_set_rate")
public func hy_player_set_rate(_ p: UnsafeMutableRawPointer, _ rate: Float) {
    let clamped = max(0.75, min(2.0, rate))
    let it = player(p)
    it.enableRate = true
    it.rate = clamped
}
