import AVFoundation
import Foundation

// Audio and video files decoded by AVFoundation (mp4, mov, m4a, mp3, wav, aac, flac…, video tracks
// skipped) to the 16 kHz mono 16-bit WAV the recognizer reads: what afconvert can't open (videos).

/// Decodes `source`'s first audio track into a WAV at `target`. 0 on success, 1 when the file has no
/// audio track, 2 when AVFoundation can't read it.
@_cdecl("hy_media_to_wav16k")
public func hy_media_to_wav16k(_ source: UnsafePointer<CChar>, _ target: UnsafePointer<CChar>) -> Int32 {
    let asset = AVURLAsset(url: URL(fileURLWithPath: String(cString: source)))
    let done = DispatchSemaphore(value: 0)
    var tracks: [AVAssetTrack] = []
    asset.loadTracks(withMediaType: .audio) { loaded, _ in
        tracks = loaded ?? []
        done.signal()
    }
    done.wait()
    guard let track = tracks.first else { return 1 }
    guard let reader = try? AVAssetReader(asset: asset) else { return 2 }
    let output = AVAssetReaderTrackOutput(track: track, outputSettings: [
        AVFormatIDKey: kAudioFormatLinearPCM, AVSampleRateKey: 16000, AVNumberOfChannelsKey: 1,
        AVLinearPCMBitDepthKey: 16, AVLinearPCMIsFloatKey: false, AVLinearPCMIsBigEndianKey: false,
        AVLinearPCMIsNonInterleaved: false,
    ])
    guard reader.canAdd(output) else { return 2 }
    reader.add(output)
    guard reader.startReading() else { return 2 }
    let path = String(cString: target)
    guard FileManager.default.createFile(atPath: path, contents: nil), let file = FileHandle(forWritingAtPath: path) else { return 2 }
    defer { try? file.close() }
    let maxWavDataBytes: UInt64 = UInt64(UInt32.max) - 36
    file.write(Data(count: 44))
    var bytes: UInt64 = 0
    while let buffer = output.copyNextSampleBuffer() {
        guard let block = CMSampleBufferGetDataBuffer(buffer) else { continue }
        let length = CMBlockBufferGetDataLength(block)
        guard length >= 0 else { continue }
        let addBytes = UInt64(length)
        guard bytes <= maxWavDataBytes && addBytes <= maxWavDataBytes - bytes else {
            reader.cancelReading()
            try? file.close()
            try? FileManager.default.removeItem(atPath: path)
            return 2
        }
        var data = Data(count: length)
        let status = data.withUnsafeMutableBytes { CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: length, destination: $0.baseAddress!) }
        if status == kCMBlockBufferNoErr {
            file.write(data)
            bytes += addBytes
        }
    }
    guard reader.status == .completed, bytes <= maxWavDataBytes else { return 2 }
    let dataSize = UInt32(bytes)
    var header = Data()
    func put32(_ v: UInt32) { withUnsafeBytes(of: v.littleEndian) { header.append(contentsOf: $0) } }
    func put16(_ v: UInt16) { withUnsafeBytes(of: v.littleEndian) { header.append(contentsOf: $0) } }
    header.append(contentsOf: Array("RIFF".utf8)); put32(36 + dataSize)
    header.append(contentsOf: Array("WAVEfmt ".utf8)); put32(16); put16(1); put16(1); put32(16000); put32(32000); put16(2); put16(16)
    header.append(contentsOf: Array("data".utf8)); put32(dataSize)
    file.seek(toFileOffset: 0)
    file.write(header)
    return 0
}
