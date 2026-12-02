import Foundation
import AVFoundation

/// Saves a clip's sound as an MP3 next to it ("Replay 18.01.45.mp3"), with Rewind's own encoder (MP3Encoder).
/// The sound is the clip's own track, the one that plays: what you hear in the player.
@MainActor
final class MP3Saver: ObservableObject {
    static let shared = MP3Saver()
    /// The clip being saved, and how far along it is (0…1).
    @Published private(set) var busy: URL?
    @Published private(set) var progress: Double = 0

    /// "Save as MP3", or "MP3… 43%" while that clip is being saved.
    func buttonTitle(for url: URL) -> String {
        busy == url ? "MP3… \(Int(progress * 100))%" : "Save as MP3"
    }

    func save(_ url: URL) {
        guard busy == nil else { return }
        busy = url
        progress = 0
        Task {
            do {
                let dest = try await Self.write(url) { p in MP3Saver.shared.progress = p }
                busy = nil
                Toast.show("Saved as MP3", "\(dest.lastPathComponent) · next to the clip",
                           icon: "music.note", tint: Theme.accent, duration: 5,
                           button: ("Show in Finder", { OverlayController.shared.hide(); reveal(dest) }))
            } catch {
                busy = nil
                Toast.error("Couldn't save the MP3", error)
            }
        }
    }

    /// The clip's first sound track, encoded at 192 kbps. Returns the new file.
    nonisolated static func write(_ url: URL, bitrate: Int = 192,
                                  progress: @escaping @MainActor (Double) -> Void = { _ in }) async throws -> URL {
        let asset = AVURLAsset(url: url)
        guard let track = try await asset.loadTracks(withMediaType: .audio).first else {
            throw RewindError("This clip has no sound.")
        }
        let duration = try await asset.load(.duration).seconds
        let formats = try await track.load(.formatDescriptions)
        let sourceChannels = formats.first.flatMap { CMAudioFormatDescriptionGetStreamBasicDescription($0)?.pointee.mChannelsPerFrame } ?? 2
        let channels = sourceChannels == 1 ? 1 : 2
        let rate = 48_000

        let reader = try AVAssetReader(asset: asset)
        let output = AVAssetReaderTrackOutput(track: track, outputSettings: [
            AVFormatIDKey: kAudioFormatLinearPCM, AVLinearPCMBitDepthKey: 32, AVLinearPCMIsFloatKey: true,
            AVLinearPCMIsNonInterleaved: false, AVLinearPCMIsBigEndianKey: false,
            AVSampleRateKey: rate, AVNumberOfChannelsKey: channels,
        ])
        output.alwaysCopiesSampleData = false
        guard reader.canAdd(output) else { throw RewindError("Couldn't read the clip's sound.") }
        reader.add(output)
        guard reader.startReading() else { throw reader.error ?? RewindError("Couldn't read the clip's sound.") }

        let dir = url.deletingLastPathComponent(), base = url.deletingPathExtension().lastPathComponent
        let tmp = dir.appendingPathComponent(".\(base)-\(UUID().uuidString).mp3.part")
        guard FileManager.default.createFile(atPath: tmp.path, contents: nil),
              let file = try? FileHandle(forWritingTo: tmp) else {
            throw RewindError("Couldn't write in \(dir.lastPathComponent).")
        }
        let encoder = MP3Encoder(sampleRate: rate, channels: channels, bitrate: bitrate)
        var done = 0, lastReport = 0.0
        do {
            while let sample = output.copyNextSampleBuffer() {
                try Task.checkCancellation()
                guard let block = CMSampleBufferGetDataBuffer(sample) else { continue }
                var length = 0
                var pointer: UnsafeMutablePointer<CChar>?
                guard CMBlockBufferGetDataPointer(block, atOffset: 0, lengthAtOffsetOut: nil, totalLengthOut: &length,
                                                  dataPointerOut: &pointer) == kCMBlockBufferNoErr, let pointer else { continue }
                let frames = length / (4 * channels)
                // A block buffer can be in pieces; copy it out whole when it is.
                var data: Data
                if CMBlockBufferIsRangeContiguous(block, atOffset: 0, length: length) {
                    data = pointer.withMemoryRebound(to: Float.self, capacity: frames * channels) {
                        encoder.encode($0, frames: frames)
                    }
                } else {
                    var copy = [Float](repeating: 0, count: frames * channels)
                    _ = copy.withUnsafeMutableBytes { CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: length, destination: $0.baseAddress!) }
                    data = copy.withUnsafeBufferPointer { encoder.encode($0.baseAddress!, frames: frames) }
                }
                try file.write(contentsOf: data)
                done += frames
                let p = duration > 0 ? min(Double(done) / (duration * Double(rate)), 1) : 0
                if p - lastReport >= 0.02 { lastReport = p; Task { @MainActor in progress(p) } } // never waits on the main thread
            }
            guard reader.status == .completed else { throw reader.error ?? RewindError("Couldn't read the clip's sound.") }
            try file.write(contentsOf: encoder.finish())
            try file.close()
        } catch {
            reader.cancelReading()
            try? file.close()
            try? FileManager.default.removeItem(at: tmp)
            throw error
        }
        var dest = dir.appendingPathComponent(base).appendingPathExtension("mp3")
        var n = 2
        while FileManager.default.fileExists(atPath: dest.path) {
            dest = dir.appendingPathComponent("\(base) \(n)").appendingPathExtension("mp3")
            n += 1
        }
        try FileManager.default.moveItem(at: tmp, to: dest)
        Task { @MainActor in progress(1) }
        return dest
    }
}
