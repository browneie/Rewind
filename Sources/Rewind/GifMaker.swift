import AVFoundation
import ImageIO
import UniformTypeIdentifiers
import VideoToolbox

/// Saves part of a clip as a looping, silent GIF, small enough to post: 480 pixels wide at about 14 fps.
enum GifMaker {
    static let maxSeconds = 20.0, width = 480
    /// GIF times are in hundredths of a second.
    static let frameTime = 0.07

    static func make(_ source: URL, range: CMTimeRange, to dest: URL, progress: @escaping @MainActor (Double) -> Void) async throws {
        let seconds = range.duration.seconds
        guard seconds <= maxSeconds + 0.05 else { throw RewindError("GIFs can be up to \(Int(maxSeconds)) seconds. Drag the handles closer together.") }
        let asset = AVURLAsset(url: source)
        guard let track = try await asset.loadTracks(withMediaType: .video).first else { throw RewindError("This clip has no video.") }
        let size = try await track.load(.naturalSize)
        let scale = min(Double(width) / size.width, 1)
        let reader = try AVAssetReader(asset: asset)
        reader.timeRange = range
        let out = AVAssetReaderTrackOutput(track: track, outputSettings: [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA,
            kCVPixelBufferWidthKey as String: Int(size.width * scale / 2) * 2,
            kCVPixelBufferHeightKey as String: Int(size.height * scale / 2) * 2,
        ])
        out.alwaysCopiesSampleData = false
        reader.add(out)
        guard reader.startReading() else { throw reader.error ?? RewindError("Couldn't read the clip.") }

        let count = max(Int(seconds / frameTime), 1)
        let tmp = dest.deletingLastPathComponent().appendingPathComponent(".gif-\(UUID().uuidString).gif")
        defer { try? FileManager.default.removeItem(at: tmp) }
        guard let gif = CGImageDestinationCreateWithURL(tmp as CFURL, UTType.gif.identifier as CFString, count, nil) else {
            throw RewindError("Couldn't create the GIF.")
        }
        CGImageDestinationSetProperties(gif, [kCGImagePropertyGIFDictionary: [kCGImagePropertyGIFLoopCount: 0]] as CFDictionary)
        let delay = [kCGImagePropertyGIFDictionary: [kCGImagePropertyGIFDelayTime: frameTime]] as CFDictionary
        // Screen recordings only have frames when something moved, so each GIF frame shows the latest one by then.
        var next = out.copyNextSampleBuffer(), current: CGImage?
        for i in 0..<count {
            let t = range.start.seconds + Double(i) * frameTime
            var latest: CVPixelBuffer?
            while let n = next, n.presentationTimeStamp.seconds <= t + 0.001 || current == nil && latest == nil {
                latest = n.imageBuffer ?? latest
                next = out.copyNextSampleBuffer()
            }
            if let latest { VTCreateCGImageFromCVPixelBuffer(latest, options: nil, imageOut: &current) }
            guard let current else { throw reader.error ?? RewindError("Couldn't read the clip.") }
            CGImageDestinationAddImage(gif, current, delay)
            let p = Double(i + 1) / Double(count)
            if i % 5 == 0 { Task { @MainActor in progress(p) } }
        }
        reader.cancelReading()
        guard CGImageDestinationFinalize(gif) else { throw RewindError("Couldn't write the GIF.") }
        try FileManager.default.moveItem(at: tmp, to: dest)
    }
}
