import AVFoundation
import AppKit
import ImageIO
import UniformTypeIdentifiers

extension ClipPreview {
    /// Saves the frame on screen as a full-size PNG next to the clip.
    func saveFrame() {
        guard let item, item.isVideo else { return }
        player.pause()
        let at = player.currentTime(), url = item.url
        Task {
            do {
                let dest = try await FrameSaver.save(url, at: at)
                if item.isRenamed { ClipTags.set(dest, .kind, "screenshot") } // its name can't say it's Rewind's
                ClipTags.set(dest, .game, item.game)
                ClipLibrary.shared.refreshIfShown()
                Toast.show("Frame saved", dest.lastPathComponent, icon: "camera.fill", tint: Theme.screenshot, duration: 5,
                           button: ("Copy", { ClipSharer.shared.copy(dest) })) { OverlayController.shared.show(preview: dest) }
            } catch { Toast.error("Couldn't save the frame", error) }
        }
    }
}

enum FrameSaver {
    static func save(_ clip: URL, at time: CMTime) async throws -> URL {
        let gen = AVAssetImageGenerator(asset: AVURLAsset(url: clip))
        gen.appliesPreferredTrackTransform = true
        gen.requestedTimeToleranceBefore = .zero
        gen.requestedTimeToleranceAfter = .zero
        let image = try await gen.image(at: time).image
        let t = max(time.seconds, 0)
        let dest = ClipTrimmer.outputURL(for: clip, label: String(format: "frame %d.%05.2f", Int(t) / 60, t.truncatingRemainder(dividingBy: 60)), ext: "png")
        guard let out = CGImageDestinationCreateWithURL(dest as CFURL, UTType.png.identifier as CFString, 1, nil) else {
            throw RewindError("Couldn't create \(dest.lastPathComponent).")
        }
        CGImageDestinationAddImage(out, image, nil)
        guard CGImageDestinationFinalize(out) else { throw RewindError("Couldn't write \(dest.lastPathComponent).") }
        return dest
    }
}
