import AppKit
import AVFoundation
import CryptoKit
import VideoToolbox

/// The motion blur add-on: which one Trim uses. (The Windows app only has f0e's.)
enum BlurKind: String, CaseIterable { case apple, f0e }

/// Settings → Add-ons → Motion blur.
struct BlurOptions {
    var kind = BlurKind.apple
    /// 1 to 100, for both kinds.
    var strength = 45
    /// f0e only: the new clip's frame rate, 0 for the clip's own.
    var fps = 0
    /// f0e only: everything from the settings of the user's own blur app, instead of `strength` and `fps`.
    var ownSettings = false
}

/// macOS's own motion blur, one frame at a time. The keys are drawn after it, so they stay sharp.
@available(macOS 15.4, *)
final class AppleBlur {
    static let pixels = kCVPixelFormatType_64RGBAHalf // the only kind it takes
    private let processor = VTFrameProcessor()
    private let strength: Int
    private let pool: CVPixelBufferPool
    private var previous: VTFrameProcessorFrame?, current: CMSampleBuffer?, started = false

    init(width: Int, height: Int, strength: Int) throws {
        guard VTMotionBlurConfiguration.isSupported,
              let config = VTMotionBlurConfiguration(frameWidth: width, frameHeight: height, usePrecomputedFlow: false, qualityPrioritization: .quality,
                                                     revision: VTMotionBlurConfiguration.defaultRevision) else {
            throw RewindError("Apple's blur doesn't work with this clip on this Mac. Pick f0e blur in Settings, Add-ons.")
        }
        self.strength = min(max(strength, 1), 100)
        var made: CVPixelBufferPool?
        CVPixelBufferPoolCreate(nil, nil, config.destinationPixelBufferAttributes as CFDictionary, &made)
        guard let made else { throw RewindError("There isn't enough memory to blur this clip.") }
        pool = made
        try processor.startSession(configuration: config)
    }

    deinit { processor.endSession() }

    /// The next frame of `source`, blurred. It looks one frame ahead. nil at the end.
    func next(from source: () -> CMSampleBuffer?) throws -> CMSampleBuffer? {
        func picture() -> CMSampleBuffer? { while let s = source() { if s.imageBuffer != nil { return s } }; return nil }
        if !started { current = picture() }
        guard let sample = current else { return nil }
        let after = picture()
        var out: CVPixelBuffer?
        CVPixelBufferPoolCreatePixelBuffer(nil, pool, &out)
        func frame(_ s: CMSampleBuffer?) -> VTFrameProcessorFrame? { s.flatMap { s in s.imageBuffer.flatMap { VTFrameProcessorFrame(buffer: $0, presentationTimeStamp: s.presentationTimeStamp) } } }
        guard let out, let now = frame(sample), let to = VTFrameProcessorFrame(buffer: out, presentationTimeStamp: sample.presentationTimeStamp),
              let job = VTMotionBlurParameters(sourceFrame: now, nextFrame: frame(after), previousFrame: previous, nextOpticalFlow: nil, previousOpticalFlow: nil,
                                               motionBlurStrength: strength, submissionMode: started ? .sequential : .random, destinationFrame: to) else {
            throw RewindError("Couldn't blur this clip.")
        }
        // The async version returns before the picture is ready, which gives black frames.
        let done = DispatchSemaphore(value: 0)
        nonisolated(unsafe) var failure: Error?
        processor.process(parameters: job) { _, error in failure = error; done.signal() }
        done.wait()
        if let failure { throw failure }
        CVBufferPropagateAttachments(now.buffer, out)
        (previous, current, started) = (now, after, true)
        return sample.with(image: out)
    }
}

/// f0e's blur (github.com/f0e/blur), as its own program: it's GPL-3.0, so nothing of it is in Rewind. Turning it on downloads
/// the official release, one version whose checksums are written down here.
enum F0eBlur {
    static let size: Int64 = 143_448_576, programSize: Int64 = 1_074_675
    private static let release = "https://github.com/f0e/blur/releases/download/v2.45/"
    private static let files = [
        ("blur-macOS-Release-arm64.dmg", "0efd73a2308d4c61e86dc9cc68c0185552ad994b73202d296587c06e6bc3076f"),
        ("blur-cli-macOS-Release-arm64.tar.gz", "ebfd4987fd4d0c0e5596d0a956650b5568bc55a16aae2949695416709508d458"),
    ]
    /// The uninstaller removes this.
    private static let folder = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("Rewind/blur")
    private static var app: URL { folder.appendingPathComponent("blur.app") }
    private static var program: URL { app.appendingPathComponent("Contents/MacOS/blur-cli") }
    /// The settings of the blur app, for people who use it.
    static let ownSettings = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("blur/.blur-config.cfg")

    #if arch(arm64)
    static let supported = true
    #else
    static let supported = false // it only comes for Apple silicon
    #endif
    static var isInstalled: Bool { FileManager.default.isExecutableFile(atPath: program.path) }

    /// The user's own blur app, when it's the version Rewind knows. It doesn't come with the command-line program.
    static func ownApp() -> URL? {
        NSWorkspace.shared.urlsForApplications(withBundleIdentifier: "com.f0e.blur").first {
            $0.path != app.path && (try? checksum($0.appendingPathComponent("Contents/MacOS/Blur"))) == "4624e614f061706c927ec6acb9b2ee95dfd09dfc81c0c67b531ff040e58f5362"
        }
    }

    static func remove() throws { try FileManager.default.removeItem(at: folder) }

    static func install() async throws {
        let fm = FileManager.default
        let work = fm.temporaryDirectory.appendingPathComponent("Rewind-blur-\(UUID().uuidString)")
        try fm.createDirectory(at: work, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: work) }
        let own = ownApp()
        for (name, sum) in own == nil ? files : [files[1]] {
            let (tmp, response) = try await URLSession.shared.download(from: URL(string: release + name)!)
            guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw RewindError("GitHub didn't send blur. Try again later.") }
            let file = work.appendingPathComponent(name)
            try fm.moveItem(at: tmp, to: file)
            guard try checksum(file) == sum else { throw RewindError("The download isn't the blur release Rewind knows. Nothing was installed.") }
        }
        let mount = work.appendingPathComponent("mnt"), unpacked = work.appendingPathComponent("blur")
        try fm.createDirectory(at: unpacked, withIntermediateDirectories: true)
        if let own {
            // A copy, so the user's app stays as it is. On the same drive macOS shares the files, so it takes no room.
            try fm.copyItem(at: own, to: unpacked.appendingPathComponent("blur.app"))
        } else {
            try fm.createDirectory(at: mount, withIntermediateDirectories: true)
            try Updater.run("/usr/bin/hdiutil", ["attach", work.appendingPathComponent(files[0].0).path, "-nobrowse", "-readonly", "-noautoopen", "-mountpoint", mount.path])
            defer { Updater.eject(mount) }
            try Updater.run("/usr/bin/ditto", [mount.appendingPathComponent("blur.app").path, unpacked.appendingPathComponent("blur.app").path])
        }
        // The command-line program looks for its parts beside itself, so it goes into the app.
        try Updater.run("/usr/bin/tar", ["-xzf", work.appendingPathComponent(files[1].0).path, "-C", unpacked.path])
        try fm.moveItem(at: unpacked.appendingPathComponent("blur-cli-macOS-Release-arm64"), to: unpacked.appendingPathComponent("blur.app/Contents/MacOS/blur-cli"))
        try? fm.removeItem(at: folder) // a half-finished one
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

    /// What's written for blur to follow. `own`: the user's settings file, of which everything about the look counts; how the
    /// file is saved stays Rewind's choice, and so does its speed, as the sound has to fit.
    static func config(_ o: BlurOptions, clipFps: Int, own: String? = nil) -> String {
        // Without B-frames, which the Windows app's reader doesn't know.
        let fixed = ["timescale: false", "preview: false", "advanced: true", "video container: mp4", "custom ffmpeg filters: -c:v libx264 -preset veryfast -crf 10 -bf 0", "debug: false"]
        let keys = Set(fixed.map { $0.prefix { $0 != ":" } })
        // 45 looks like f0e's 1.6, and like Apple's at 45.
        // Settings below "advanced: false" don't count in blur either.
        let look = own?.components(separatedBy: "advanced: false")[0].split(whereSeparator: \.isNewline).filter { !keys.contains($0.prefix { $0 != ":" }) && !$0.hasPrefix("[") }.map(String.init) ?? [
            "blur: true", String(format: "blur amount: %.2f", locale: Locale(identifier: "en_US_POSIX"), Double(o.strength) / 45 * 1.6),
            "blur output fps: \(o.fps > 0 ? min(o.fps, clipFps) : clipFps)", "blur weighting: gaussian_sym",
            "interpolate: true", "interpolated fps: \(max(1200, clipFps * 5))", "interpolation method: svp",
            "deduplicate: true", "deduplicate method: svp",
        ]
        return (["[blur v2.45]"] + look + fixed).joined(separator: "\n") + "\n"
    }

    private static let lock = NSLock()
    nonisolated(unsafe) private static var running: Process?
    /// Rewind is quitting.
    static func stop() { lock.withLock { running?.terminate() } }

    /// Blurs `range` of a clip and calls `use` with a silent video of it that starts at 0.
    static func render(_ source: URL, range: CMTimeRange, options: BlurOptions, progress: @escaping @MainActor (Double) -> Void,
                       _ use: (URL) async throws -> Void) async throws {
        guard isInstalled else { throw RewindError("f0e blur isn't downloaded yet. Get it in Settings, Add-ons.") }
        let fm = FileManager.default
        let work = fm.temporaryDirectory.appendingPathComponent("Rewind-blur-\(UUID().uuidString)")
        try fm.createDirectory(at: work, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: work) }
        let part = work.appendingPathComponent("part.mp4"), config = work.appendingPathComponent("blur.cfg"), blurred = work.appendingPathComponent("blurred.mp4")
        let fps = try await steadyFps(source)
        // Rewind's clips only have frames when something moved. blur counts on a steady rate, or it would play too fast.
        try await run(app.appendingPathComponent("Contents/Resources/ffmpeg/ffmpeg"), [
            "-nostdin", "-loglevel", "error", "-ss", String(range.start.seconds), "-t", String(range.duration.seconds), "-i", source.path,
            "-map", "0:v:0", "-vf", "fps=\(fps):start_time=0", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "8", part.path,
        ], home: work)
        try Self.config(options, clipFps: fps, own: options.ownSettings ? String(contentsOf: ownSettings, encoding: .utf8) : nil).write(to: config, atomically: true, encoding: .utf8)
        try await run(program, ["-i", part.path, "-o", blurred.path, "-c", config.path], home: work, progress: progress)
        guard fm.fileExists(atPath: blurred.path) else { throw RewindError("blur couldn't do this clip. Try a shorter part.") }
        try await use(blurred)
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
    private static func run(_ tool: URL, _ args: [String], home: URL, progress: (@MainActor (Double) -> Void)? = nil) async throws {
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
        let said: String = await withCheckedContinuation { done in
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

/// Downloading f0e blur, for the settings page.
@MainActor
final class BlurDownload: ObservableObject {
    static let shared = BlurDownload()
    @Published private(set) var installed = F0eBlur.isInstalled
    @Published private(set) var busy = false
    @Published private(set) var found = false

    func look() {
        guard !installed else { return }
        Task { found = await Task.detached { F0eBlur.ownApp() != nil }.value }
    }

    func install() {
        guard !busy else { return }
        busy = true
        Task {
            do {
                try await F0eBlur.install()
                Toast.show("f0e blur is ready", "Trim a clip and turn on Motion blur.", icon: "checkmark.circle.fill", tint: Theme.accent)
            } catch { Toast.error("Couldn't get f0e blur", error) }
            installed = F0eBlur.isInstalled
            busy = false
        }
    }

    func remove() {
        do { try F0eBlur.remove() } catch { Toast.error("Couldn't remove f0e blur", error) }
        installed = F0eBlur.isInstalled
    }
}
