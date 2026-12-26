import AVFoundation
import CryptoKit

/// One version of f0e blur: where its files are and what they have to be.
struct BlurRelease: Decodable {
    struct File: Decodable { let url: URL; let sha256: String; let size: Int64 }
    let version: String
    let mac: [File]

    /// The version this Rewind was tested with. rewind-addons lists newer ones.
    static let known = BlurRelease(version: "2.45", mac: [
        File(url: URL(string: "https://github.com/f0e/blur/releases/download/v2.45/blur-macOS-Release-arm64.dmg")!,
             sha256: "0efd73a2308d4c61e86dc9cc68c0185552ad994b73202d296587c06e6bc3076f", size: 142_373_901),
        File(url: URL(string: "https://github.com/f0e/blur/releases/download/v2.45/blur-cli-macOS-Release-arm64.tar.gz")!,
             sha256: "ebfd4987fd4d0c0e5596d0a956650b5568bc55a16aae2949695416709508d458", size: 1_074_675),
    ])

    /// The list of add-ons Rewind can download, in a repo of its own so a new version doesn't need a new Rewind.
    private static let listURL = URL(string: "https://raw.githubusercontent.com/browneie/rewind-addons/main/addons.json")!
    private static let places = ["https://github.com/f0e/blur/releases/download/", "https://github.com/browneie/rewind-addons/releases/download/"]

    static func newest() async throws -> BlurRelease { try newest(in: try await list()) }

    static func list() async throws -> Data {
        let (data, response) = try await URLSession.shared.data(for: URLRequest(url: listURL, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 20))
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw RewindError("GitHub didn't send the list of add-ons.") }
        return data
    }

    /// The listed version, or the known one when that's newer. Only files from f0e's releases or Rewind's own count.
    static func newest(in data: Data) throws -> BlurRelease {
        struct List: Decodable { let blur: BlurRelease }
        let listed = try JSONDecoder().decode(List.self, from: data).blur
        guard listed.mac.count == 2, listed.mac.allSatisfy({ f in places.contains { f.url.absoluteString.hasPrefix($0) } && !f.url.path.contains("..") }) else {
            throw RewindError("The list of add-ons points somewhere Rewind doesn't download from.")
        }
        return Updater.isNewer(listed.version, than: known.version) ? listed : known
    }
}

/// f0e's blur (github.com/f0e/blur), as its own program: it's GPL-3.0, so nothing of it is in Rewind. This is Rewind's own copy,
/// downloaded when the user asks for it; a blur app they installed themselves is left alone.
enum F0eBlur {
    /// The uninstaller removes this.
    private static let folder = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("Rewind/blur")
    private static var app: URL { folder.appendingPathComponent("blur.app") }
    private static var program: URL { app.appendingPathComponent("Contents/MacOS/blur-cli") }
    private static var versionFile: URL { folder.appendingPathComponent("version") }
    /// nil when it isn't downloaded.
    static var version: String? { isInstalled ? try? String(contentsOf: versionFile, encoding: .utf8) : nil }

    #if arch(arm64)
    static let supported = true
    #else
    static let supported = false // it only comes for Apple silicon
    #endif
    static var isInstalled: Bool { FileManager.default.isExecutableFile(atPath: program.path) }

    static func remove() throws { try FileManager.default.removeItem(at: folder) }

    static func install(_ release: BlurRelease) async throws {
        let fm = FileManager.default
        let work = fm.temporaryDirectory.appendingPathComponent("Rewind-blur-\(UUID().uuidString)")
        try fm.createDirectory(at: work, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: work) }
        var files: [URL] = []
        for part in release.mac {
            let (tmp, response) = try await URLSession.shared.download(from: part.url)
            guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw RewindError("GitHub didn't send blur. Try again later.") }
            let file = work.appendingPathComponent("download\(files.count)")
            try fm.moveItem(at: tmp, to: file)
            guard try checksum(file) == part.sha256.lowercased() else { throw RewindError("The download isn't the blur release Rewind knows. Nothing was installed.") }
            files.append(file)
        }
        let mount = work.appendingPathComponent("mnt"), unpacked = work.appendingPathComponent("blur")
        try fm.createDirectory(at: unpacked, withIntermediateDirectories: true)
        try fm.createDirectory(at: mount, withIntermediateDirectories: true)
        try Updater.run("/usr/bin/hdiutil", ["attach", files[0].path, "-nobrowse", "-readonly", "-noautoopen", "-mountpoint", mount.path])
        defer { Updater.eject(mount) }
        try Updater.run("/usr/bin/ditto", [mount.appendingPathComponent("blur.app").path, unpacked.appendingPathComponent("blur.app").path])
        // The command-line program looks for its parts beside itself, so it goes into the app.
        try Updater.run("/usr/bin/tar", ["-xzf", files[1].path, "-C", unpacked.path])
        try fm.moveItem(at: unpacked.appendingPathComponent("blur-cli-macOS-Release-arm64"), to: unpacked.appendingPathComponent("blur.app/Contents/MacOS/blur-cli"))
        try release.version.write(to: unpacked.appendingPathComponent("version"), atomically: true, encoding: .utf8)
        try? fm.removeItem(at: folder) // an older version
        try fm.createDirectory(at: folder.deletingLastPathComponent(), withIntermediateDirectories: true)
        try fm.moveItem(at: unpacked, to: folder)
        guard isInstalled else { throw RewindError("The download has no blur in it.") }
    }

    static func checksum(_ file: URL) throws -> String {
        let h = try FileHandle(forReadingFrom: file)
        defer { try? h.close() }
        var sha = SHA256()
        while let part = try h.read(upToCount: 1 << 22), !part.isEmpty { sha.update(data: part) }
        return sha.finalize().map { String(format: "%02x", $0) }.joined()
    }

    private static let lock = NSLock()
    nonisolated(unsafe) private static var running: Process?
    /// The user stopped it, or Rewind is quitting. blur ignores being asked to end, and has helpers of its own: they're one
    /// process group, which `Process` names after the first.
    static func stop() { lock.withLock { if let running { kill(-running.processIdentifier, SIGKILL) } } }

    /// Blurs `range` of a clip and calls `use` with a silent video of it that starts at 0. When the preset changes the speed, it
    /// also gets the sounds of `heard` at that speed.
    static func render(_ source: URL, range: CMTimeRange, preset: BlurPreset, heard: URL, progress: @escaping @MainActor (Double) -> Void,
                       _ use: (_ picture: URL, _ sound: URL?) async throws -> Void) async throws {
        guard isInstalled else { throw RewindError("f0e blur isn't downloaded yet. Get it in Settings, Add-ons.") }
        let fm = FileManager.default
        let work = fm.temporaryDirectory.appendingPathComponent("Rewind-blur-\(UUID().uuidString)")
        try fm.createDirectory(at: work, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: work) }
        let part = work.appendingPathComponent("part.mp4"), config = work.appendingPathComponent("blur.cfg"), blurred = work.appendingPathComponent("blurred.mp4")
        let fps = try await steadyFps(source), speed = preset.speed, ffmpeg = app.appendingPathComponent("Contents/Resources/ffmpeg/ffmpeg")
        let cut = ["-nostdin", "-loglevel", "error", "-ss", String(range.start.seconds), "-t", String(range.duration.seconds), "-i"]
        // Rewind's clips only have frames when something moved. blur counts on a steady rate, or it would play too fast.
        try await run(ffmpeg, cut + [source.path, "-map", "0:v:0", "-vf", "fps=\(fps):start_time=0" + (speed == 1 ? "" : ",setpts=N/(\(Double(fps) * speed)*TB)")]
            + (speed == 1 ? [] : ["-r", String(Double(fps) * speed)])
            + ["-t", String(range.duration.seconds / speed), // the last frame may have stayed on screen past the end
               "-c:v", "libx264", "-preset", "ultrafast", "-crf", "8", part.path], home: work)
        var sound: URL?
        if speed != 1, try await !AVURLAsset(url: heard).loadTracks(withMediaType: .audio).isEmpty {
            let file = work.appendingPathComponent("sound.mp4")
            try await run(ffmpeg, cut + [heard.path, "-map", "0:a", "-af", soundFilter(preset), "-c:a", "aac", "-b:a", "256k", file.path], home: work)
            sound = file
        }
        try preset.config(clipFps: fps).write(to: config, atomically: true, encoding: .utf8)
        try await run(program, ["-i", part.path, "-o", blurred.path, "-c", config.path], home: work, progress: progress)
        guard fm.fileExists(atPath: blurred.path) else { throw RewindError("blur couldn't do this clip. Try a shorter part.") }
        try await use(blurred, sound)
    }

    /// The sound at the preset's speed, the way blur does it: the input changes the pitch, the output only when asked.
    static func soundFilter(_ p: BlurPreset) -> String {
        func pitched(_ by: Double) -> [String] { ["asetrate=\(Int((48000 * by).rounded()))", "aresample=48000"] }
        let out = p.outputScale // one atempo only goes down to half speed
        return (["aresample=48000"] + (p.inputScale == 1 ? [] : pitched(1 / p.inputScale))
            + (out == 1 ? [] : p.on("adjust timescaled audio pitch") ? pitched(out) : out < 0.5 ? ["atempo=\(out.squareRoot())", "atempo=\(out.squareRoot())"] : ["atempo=\(out)"])).joined(separator: ",")
    }

    /// The rate frames come at while the picture moves: the usual gap between two.
    private static func steadyFps(_ source: URL) async throws -> Int {
        let asset = AVURLAsset(url: source)
        guard let track = try await asset.loadTracks(withMediaType: .video).first else { throw RewindError("This clip has no video.") }
        let reader = try AVAssetReader(asset: asset), out = AVAssetReaderTrackOutput(track: track, outputSettings: nil)
        reader.add(out)
        guard reader.startReading() else { throw reader.error ?? RewindError("Couldn't read the clip.") }
        defer { reader.cancelReading() }
        var times: [Double] = []
        while times.count < 2000, let s = out.copyNextSampleBuffer() { if s.numSamples > 0 { times.append(s.presentationTimeStamp.seconds) } }
        return steadyFps(times)
    }

    static func steadyFps(_ times: [Double]) -> Int {
        let sorted = times.sorted(), gaps = zip(sorted.dropFirst(), sorted).map { $0 - $1 }.filter { $0 > 0.001 }.sorted()
        return gaps.isEmpty ? 60 : min(max(Int((1 / gaps[gaps.count / 2]).rounded()), 10), 240)
    }

    /// `home`: blur keeps its own files there instead of in the user's blur settings.
    static func run(_ tool: URL, _ args: [String], home: URL, progress: (@MainActor (Double) -> Void)? = nil) async throws {
        try Task.checkCancellation()
        let p = Process(), pipe = Pipe()
        p.executableURL = tool
        p.arguments = args
        p.environment = ProcessInfo.processInfo.environment.merging(["HOME": home.path]) { $1 }
        p.currentDirectoryURL = home
        p.standardOutput = pipe
        p.standardError = pipe
        let ended = DispatchSemaphore(value: 0)
        p.terminationHandler = { _ in ended.signal() }
        try lock.withLock { try p.run(); running = p }
        defer { lock.withLock { running = nil } }
        let said: String = await withTaskCancellationHandler {
            await withCheckedContinuation { done in
                DispatchQueue(label: "rewind.blur").async {
                    var last = ""
                    while case let d = pipe.fileHandleForReading.availableData, !d.isEmpty {
                        let text = String(decoding: d, as: UTF8.self)
                        last = String((last + text).suffix(600))
                        if let progress, let f = fraction(text) { Task { @MainActor in progress(f) } }
                    }
                    ended.wait()
                    done.resume(returning: last)
                }
            }
        } onCancel: { stop() }
        try Task.checkCancellation()
        guard p.terminationStatus == 0 else {
            Log.info("\(tool.lastPathComponent) ended with \(p.terminationStatus): \(said)")
            throw RewindError("blur couldn't do this clip. Rewind's log says why.")
        }
    }

    /// The last "28.3% complete" in what blur says, as 0 to 1.
    static func fraction(_ text: String) -> Double? {
        guard let end = text.range(of: "% complete", options: .backwards) else { return nil }
        return Double(text[..<end.lowerBound].reversed().prefix { $0.isNumber || $0 == "." }.reversed().map(String.init).joined()).map { $0 / 100 }
    }
}

/// Downloading and updating f0e blur, for the settings page and Trim.
@MainActor
final class BlurDownload: ObservableObject {
    static let shared = BlurDownload()
    @Published private(set) var version = F0eBlur.version
    @Published private(set) var busy = false
    /// A newer version than the one downloaded.
    @Published private(set) var update: BlurRelease?
    var installed: Bool { version != nil }
    static let size = ByteCountFormatter.string(fromByteCount: BlurRelease.known.mac.reduce(0) { $0 + $1.size }, countStyle: .file)

    /// Part of Rewind's own update check. `tell`: with a notice too.
    func checkForUpdate(tell: Bool) async {
        guard let version, !busy else { return }
        do {
            let newest = try await BlurRelease.newest()
            update = Updater.isNewer(newest.version, than: version) ? newest : nil
            guard tell, update != nil else { return }
            Toast.show("f0e blur \(newest.version) is available", "Click to update the add-on.", icon: "arrow.down.circle.fill", tint: Theme.accent, duration: 12, closable: true) {
                BlurDownload.shared.install()
            }
        } catch { Log.error("add-on update check", error) }
    }

    func install() {
        guard !busy else { return }
        busy = true
        Task {
            do {
                var release = BlurRelease.known
                do { release = try await .newest() } catch { Log.error("list of add-ons, using the version Rewind knows", error) }
                try await F0eBlur.install(release)
                update = nil
                Toast.show("f0e blur \(release.version) is ready", "Trim a clip and turn on Motion blur.", icon: "checkmark.circle.fill", tint: Theme.accent)
            } catch { Toast.error("Couldn't get f0e blur", error) }
            version = F0eBlur.version
            busy = false
        }
    }

    func remove() {
        do { try F0eBlur.remove(); update = nil } catch { Toast.error("Couldn't remove f0e blur", error) }
        version = F0eBlur.version
    }
}
