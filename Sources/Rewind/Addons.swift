import AVFoundation
import SwiftUI

/// What an add-on is and what it wants, from its addon.json (github.com/browneie/rewind-addons explains every field).
struct Addon: Codable, Identifiable, Equatable {
    struct Download: Codable, Equatable { let url: URL; let sha256: String; let size: Int64 }
    let id, name, version, author, description: String
    /// "clip": a button on every clip. "trim": something Trim can save as. "settings": a part of Rewind, see `feature`.
    let place: String
    var button, icon, input, `extension`: String?
    var width: Int?
    var fps, maxSeconds: Double?
    var copy: Bool?
    /// Formats of Rewind's own converter that this adds to Trim. An add-on with these has no program.
    var formats: [String]?
    /// A part of Rewind that only exists once this is installed. An add-on with this has no program either.
    var feature: String?
    var hasProgram: Bool { formats == nil && feature == nil }
    /// Only in the online list, and only for the systems it works on.
    var mac: Download?

    /// Its id and extension become parts of file names, so nothing else gets through.
    var isValid: Bool {
        func matches(_ text: String?, _ pattern: String) -> Bool { text?.range(of: "^(\(pattern))$", options: .regularExpression) != nil && text?.contains("\n") == false }
        guard matches(id, "[a-z0-9][a-z0-9-]{0,39}"), !name.isEmpty else { return false }
        if place == "settings" { return ["keys", "phone", "recap"].contains(feature) }
        guard place == "clip" || place == "trim", feature == nil else { return false }
        return formats != nil || matches(`extension`, "[a-z0-9]{1,5}") && ["clip", "frames", "sound"].contains(input) && button?.isEmpty == false
            && (16...3840).contains(width ?? 480) && (1...240).contains(fps ?? 30) && (maxSeconds ?? 1) > 0
    }
    var label: String { button ?? name }
    var symbol: String { ["music": "music.note", "picture": "photo", "film": "film", "text": "text.quote", "share": "square.and.arrow.up"][icon ?? ""] ?? "puzzlepiece.extension" }
}

/// Add-ons are programs of their own that Rewind downloads and runs, so one that breaks can't take a recording with it.
enum AddonProgram {
    /// Where one is installed. The uninstaller removes this.
    static let folder = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("Rewind/addons")
    private static let downloads = "https://raw.githubusercontent.com/browneie/rewind-addons/main/downloads/"

    static func installed(in folder: URL = folder) -> [Addon] {
        ((try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? []).compactMap { dir in
            (try? Data(contentsOf: dir.appendingPathComponent("addon.json"))).flatMap { try? JSONDecoder().decode(Addon.self, from: $0) }
                .flatMap { $0.isValid && $0.id == dir.lastPathComponent ? $0 : nil }
        }.sorted { $0.name < $1.name }
    }

    /// The ones in the online list that work on a Mac.
    static func listed(in data: Data) throws -> [Addon] {
        struct List: Decodable { let addons: [Addon]? }
        return (try JSONDecoder().decode(List.self, from: data).addons ?? []).filter {
            $0.isValid && $0.mac.map { $0.url.absoluteString.hasPrefix(downloads) && !$0.url.path.contains("..") } == true
        }
    }

    static func install(_ addon: Addon, in folder: URL = folder) async throws {
        guard let download = addon.mac else { throw RewindError("\(addon.name) isn't made for Macs.") }
        let fm = FileManager.default
        let work = fm.temporaryDirectory.appendingPathComponent("Rewind-addon-\(UUID().uuidString)")
        try fm.createDirectory(at: work, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: work) }
        let (tmp, response) = try await URLSession.shared.download(from: download.url)
        defer { try? fm.removeItem(at: tmp) }
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw RewindError("GitHub didn't send \(addon.name). Try again later.") }
        guard try F0eBlur.checksum(tmp) == download.sha256.lowercased() else { throw RewindError("The download isn't the one on the list. Nothing was installed.") }
        let unpacked = work.appendingPathComponent(addon.id)
        try Updater.run("/usr/bin/ditto", ["-xk", tmp.path, unpacked.path])
        guard let new = installed(in: work).first, new.version == addon.version,
              !new.hasProgram || fm.isExecutableFile(atPath: unpacked.appendingPathComponent("run").path) else { throw RewindError("The download isn't a working add-on.") }
        try fm.createDirectory(at: folder, withIntermediateDirectories: true)
        let place = folder.appendingPathComponent(addon.id)
        try? fm.removeItem(at: place) // an older version
        try fm.moveItem(at: unpacked, to: place)
    }

    private static let lock = NSLock()
    nonisolated(unsafe) private static var running: Process?
    /// Rewind is quitting.
    static func stop() { lock.withLock { running?.terminate() } }

    /// Runs an add-on on part of a clip and puts what it made at `dest`.
    static func run(_ addon: Addon, on clip: URL, range: CMTimeRange, to dest: URL, in folder: URL = folder, progress: @escaping @MainActor (Double) -> Void) async throws {
        let seconds = range.duration.seconds
        if let most = addon.maxSeconds, seconds > most + 0.05 { throw RewindError("\(addon.label) can be up to \(Int(most)) seconds. Drag the handles closer together.") }
        let made = dest.deletingLastPathComponent().appendingPathComponent(".addon-\(UUID().uuidString).\(addon.extension ?? "tmp")")
        defer { try? FileManager.default.removeItem(at: made) }
        var last = 0.0
        let report = { (p: Double) in
            guard p - last >= 0.02 else { return }
            last = p
            Task { @MainActor in progress(min(p, 1)) } // never waits on the main thread
        }
        let asset = AVURLAsset(url: clip)
        let program = folder.appendingPathComponent("\(addon.id)/run")
        switch addon.input {
        case "frames":
            guard let track = try await asset.loadTracks(withMediaType: .video).first else { throw RewindError("This clip has no video.") }
            let size = try await track.load(.naturalSize), scale = min(Double(addon.width ?? Int(size.width)) / size.width, 1)
            let width = Int(size.width * scale / 2) * 2, height = Int(size.height * scale / 2) * 2, fps = addon.fps ?? 30, count = max(Int(seconds * fps + 0.001), 1)
            try start(program, ["--width", "\(width)", "--height", "\(height)", "--fps", "\(fps)", "--count", "\(count)", "--output", made.path], report) { write in
                try frames(asset, track, range: range, width: width, height: height, fps: fps, count: count) { data, done in try write(data); report(done) }
            }
        case "sound":
            guard let track = try await asset.loadTracks(withMediaType: .audio).first else { throw RewindError("This clip has no sound.") }
            let source = try await track.load(.formatDescriptions).first.flatMap { CMAudioFormatDescriptionGetStreamBasicDescription($0)?.pointee.mChannelsPerFrame }
            let channels = source == 1 ? 1 : 2
            try start(program, ["--rate", "48000", "--channels", "\(channels)", "--output", made.path], report) { write in
                try sound(asset, track, range: range, channels: channels) { data, done in try write(data); report(done) }
            }
        default:
            try start(program, ["--clip", clip.path, "--start", "\(range.start.seconds)", "--end", "\(range.end.seconds)", "--output", made.path], report) { _ in }
        }
        guard ClipSharer.fileSize(made) > 0 else { throw RewindError("\(addon.name) didn't make a file.") }
        try FileManager.default.moveItem(at: made, to: dest)
    }

    /// Starts the program, lets `feed` write to it, and waits for it. "progress 0.5" on its output counts too; what it says
    /// on its error output is why it failed.
    private static func start(_ program: URL, _ arguments: [String], _ progress: @escaping (Double) -> Void, feed: ((Data) throws -> Void) throws -> Void) throws {
        let p = Process(), input = Pipe(), output = Pipe(), errors = Pipe()
        p.executableURL = program
        p.arguments = arguments
        p.currentDirectoryURL = program.deletingLastPathComponent()
        (p.standardInput, p.standardOutput, p.standardError) = (input, output, errors)
        // An add-on that stopped early is an error, not the end of Rewind.
        _ = fcntl(input.fileHandleForWriting.fileDescriptor, F_SETNOSIGPIPE, 1)
        nonisolated(unsafe) var said = Data()
        let reading = DispatchGroup()
        DispatchQueue.global().async(group: reading) {
            while case let d = errors.fileHandleForReading.availableData, !d.isEmpty { said = (said + d).suffix(4000) }
        }
        DispatchQueue.global().async(group: reading) {
            while case let d = output.fileHandleForReading.availableData, !d.isEmpty {
                for line in String(decoding: d, as: UTF8.self).split(separator: "\n") where line.hasPrefix("progress ") { Double(line.dropFirst(9)).map(progress) }
            }
        }
        try p.run()
        lock.withLock { running = p }
        defer { lock.withLock { running = nil } }
        var problem: Error?
        do { try feed { try input.fileHandleForWriting.write(contentsOf: $0) } } catch { problem = error }
        try? input.fileHandleForWriting.close()
        // It stopped reading because it's done or broken; what it says itself is a better reason than a closed pipe.
        if let problem = problem as? RewindError { p.terminate(); p.waitUntilExit(); throw problem }
        p.waitUntilExit()
        reading.wait()
        guard p.terminationStatus == 0 else {
            let why = String(decoding: said, as: UTF8.self).split(separator: "\n").last.map(String.init)
            Log.info("add-on \(program.deletingLastPathComponent().lastPathComponent) ended with \(p.terminationStatus): \(String(decoding: said, as: UTF8.self))")
            throw RewindError(why ?? "The add-on stopped working.")
        }
    }

    /// Pictures at a steady rate, as rows of blue, green, red and an unused byte.
    private static func frames(_ asset: AVAsset, _ track: AVAssetTrack, range: CMTimeRange, width: Int, height: Int, fps: Double, count: Int, _ each: (Data, Double) throws -> Void) throws {
        let reader = try AVAssetReader(asset: asset)
        reader.timeRange = range
        let out = AVAssetReaderTrackOutput(track: track, outputSettings: [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA, kCVPixelBufferWidthKey as String: width, kCVPixelBufferHeightKey as String: height,
        ])
        out.alwaysCopiesSampleData = false
        reader.add(out)
        guard reader.startReading() else { throw RewindError("Couldn't read the clip.") }
        defer { reader.cancelReading() }
        // Screen recordings only have frames when something moved, so each picture is the latest one by then.
        var next = out.copyNextSampleBuffer(), current: Data?
        for i in 0..<count {
            let t = range.start.seconds + Double(i) / fps
            var latest: CVPixelBuffer?
            while let n = next, n.presentationTimeStamp.seconds <= t + 0.001 || current == nil && latest == nil {
                latest = n.imageBuffer ?? latest
                next = out.copyNextSampleBuffer()
            }
            if let latest {
                CVPixelBufferLockBaseAddress(latest, .readOnly)
                defer { CVPixelBufferUnlockBaseAddress(latest, .readOnly) }
                guard let base = CVPixelBufferGetBaseAddress(latest) else { throw RewindError("Couldn't read the clip.") }
                let row = CVPixelBufferGetBytesPerRow(latest)
                var data = Data(capacity: width * height * 4)
                for y in 0..<height { data.append(base.advanced(by: y * row).assumingMemoryBound(to: UInt8.self), count: width * 4) }
                current = data
            }
            guard let current else { throw RewindError("Couldn't read the clip.") }
            try each(current, Double(i + 1) / Double(count))
        }
    }

    /// The clip's own sound track, the one that plays, as 32-bit floats at 48 kHz.
    private static func sound(_ asset: AVAsset, _ track: AVAssetTrack, range: CMTimeRange, channels: Int, _ each: (Data, Double) throws -> Void) throws {
        let reader = try AVAssetReader(asset: asset)
        reader.timeRange = range
        let out = AVAssetReaderTrackOutput(track: track, outputSettings: [
            AVFormatIDKey: kAudioFormatLinearPCM, AVLinearPCMBitDepthKey: 32, AVLinearPCMIsFloatKey: true, AVLinearPCMIsNonInterleaved: false,
            AVLinearPCMIsBigEndianKey: false, AVSampleRateKey: 48_000, AVNumberOfChannelsKey: channels,
        ])
        out.alwaysCopiesSampleData = false
        guard reader.canAdd(out) else { throw RewindError("Couldn't read the clip's sound.") }
        reader.add(out)
        guard reader.startReading() else { throw RewindError("Couldn't read the clip's sound.") }
        defer { reader.cancelReading() }
        var done = 0
        while let sample = out.copyNextSampleBuffer() {
            guard let block = CMSampleBufferGetDataBuffer(sample) else { continue }
            let data = try block.dataBytes()
            done += data.count
            try each(data, Double(done) / (range.duration.seconds * 48_000 * Double(4 * channels)))
        }
        guard reader.status == .completed else { throw RewindError("Couldn't read the clip's sound.") }
    }
}

/// The add-ons that are installed and the ones that can be, for the settings page, Trim and the clip buttons.
@MainActor
final class AddonStore: ObservableObject {
    static let shared = AddonStore()
    @Published private(set) var installed = AddonProgram.installed()
    @Published private(set) var listed: [Addon] = []
    /// The one being installed.
    @Published private(set) var installing: String?
    @Published private(set) var problem: String?
    /// The clip an add-on is working on, which one, and how far along it is (0…1).
    @Published private(set) var busy: (clip: URL, addon: String)?
    @Published private(set) var progress = 0.0

    var clipAddons: [Addon] { installed.filter { $0.place == "clip" && $0.hasProgram } }
    /// What Trim's "Save as" gets from add-ons, besides formats of Rewind's own converter.
    var trimAddons: [Addon] { installed.filter { $0.place == "trim" && $0.hasProgram } }
    var formats: [ExportFormat] {
        let more = Set(installed.flatMap { $0.formats ?? [] })
        return ExportFormat.allCases.filter { $0 == .original || more.contains($0.rawValue) }
    }
    var missing: [Addon] { listed.filter { l in !installed.contains { $0.id == l.id } } }
    func update(for addon: Addon) -> Addon? { listed.first { $0.id == addon.id && Updater.isNewer($0.version, than: addon.version) } }

    func refresh() async {
        do {
            listed = try AddonProgram.listed(in: try await BlurRelease.list())
            problem = nil
        } catch {
            Log.error("list of add-ons", error)
            problem = "Couldn't get the list of add-ons. Check your connection."
        }
    }

    /// Part of Rewind's own update check.
    func checkForUpdates(tell: Bool) async {
        guard !installed.isEmpty else { return }
        await refresh()
        let newer = installed.compactMap { update(for: $0) }
        guard tell, !newer.isEmpty else { return }
        Toast.show("Add-ons have updates: \(newer.map(\.name).joined(separator: ", "))", "Update them in Settings, Add-ons.", icon: "arrow.down.circle.fill", tint: Theme.accent, duration: 12)
    }

    func install(_ addon: Addon) {
        guard installing == nil else { return }
        installing = addon.id
        Task {
            do {
                try await AddonProgram.install(addon)
                Toast.show("\(addon.name) is installed", addon.description, icon: "checkmark.circle.fill", tint: Theme.accent)
            } catch { Toast.error("Couldn't install \(addon.name)", error) }
            let new = !installed.contains { $0.id == addon.id }
            installed = AddonProgram.installed()
            if new, installed.contains(where: { $0.id == addon.id }), let feature = addon.feature { Self.turn(feature, on: true) }
            installing = nil
        }
    }

    func remove(_ addon: Addon) {
        do { try FileManager.default.removeItem(at: AddonProgram.folder.appendingPathComponent(addon.id)) } catch { Toast.error("Couldn't remove \(addon.name)", error) }
        installed = AddonProgram.installed()
        turnOffMissing()
        ClipPreview.shared.checkSaveAs()
    }

    /// Parts of Rewind whose add-on isn't installed are off. At launch, and after removing one.
    func turnOffMissing() {
        for f in ["keys", "phone", "recap"] where !installed.contains(where: { $0.feature == f }) { Self.turn(f, on: false) }
    }

    private static func turn(_ feature: String, on: Bool) {
        let s = Settings.shared
        switch feature {
        case "keys":
            s.recordInputs = on
            if on { CGRequestListenEventAccess() }
        case "phone":
            s.phoneAccess = on
            if on, s.phoneKey.isEmpty { s.phoneKey = PhoneServer.newKey() }
            PhoneServer.shared.update()
        default: s.sessionRecap = on
        }
    }

    /// "Save as MP3", or "Save as MP3… 43%" while it's working on that clip.
    func title(_ addon: Addon, for clip: URL) -> String { percent(addon, for: clip).map { "\(addon.label)… \($0)" } ?? addon.label }
    func percent(_ addon: Addon, for clip: URL) -> String? { busy.map { $0.clip == clip && $0.addon == addon.id } == true ? "\(Int(progress * 100))%" : nil }

    /// A clip button was clicked: the add-on gets the whole clip.
    func run(_ addon: Addon, on clip: URL) {
        guard busy == nil else { return }
        busy = (clip, addon.id)
        progress = 0
        Task {
            do {
                let length = try await AVURLAsset(url: clip).load(.duration)
                let dest = Self.free(clip.deletingPathExtension(), addon.extension ?? "")
                try await AddonProgram.run(addon, on: clip, range: CMTimeRange(start: .zero, duration: length), to: dest) { AddonStore.shared.progress = $0 }
                Self.saved(addon, dest)
            } catch { Toast.error("\(addon.name) didn't work", error) }
            busy = nil
        }
    }

    static func free(_ base: URL, _ ext: String) -> URL {
        var dest = base.appendingPathExtension(ext), n = 2
        while FileManager.default.fileExists(atPath: dest.path) { dest = URL(fileURLWithPath: "\(base.path) \(n)").appendingPathExtension(ext); n += 1 }
        return dest
    }

    static func saved(_ addon: Addon, _ dest: URL) {
        if addon.copy == true { ClipSharer.putOnClipboard(dest) }
        let size = ByteCountFormatter.string(fromByteCount: ClipSharer.fileSize(dest), countStyle: .file)
        Toast.show(addon.copy == true ? "Saved and copied" : "Saved", "\(dest.lastPathComponent) · \(size) · next to the clip", icon: addon.symbol, tint: Theme.accent, duration: 6,
                   button: ("Show in Finder", { OverlayController.shared.hide(); reveal(dest) }))
    }
}
