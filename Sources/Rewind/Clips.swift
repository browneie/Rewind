import AppKit
import AVKit
import ImageIO
import SwiftUI

/// A saved replay, recording or screenshot in the clips folder.
struct ClipItem: Identifiable, Hashable {
    enum Kind {
        case replay, recording, screenshot, app

        var tag: String {
            switch self {
            case .replay: "replay"
            case .recording: "recording"
            case .screenshot: "screenshot"
            case .app: "app"
            }
        }

        init?(tag: String) {
            switch tag {
            case "replay": self = .replay
            case "recording": self = .recording
            case "screenshot": self = .screenshot
            case "app": self = .app
            default: return nil
            }
        }
    }

    let url: URL
    let date: Date
    var id: URL { url }

    /// "Roblox" for clips named after the captured app.
    var appName: String? { Cleanup.appPrefix(of: url.lastPathComponent) }

    /// The game the clip is from: noted when it was saved, or the app it's named after.
    var game: String? { ClipTags.get(url, .game) ?? appName }

    var kind: Kind {
        let name = url.lastPathComponent
        if name.hasPrefix("Screenshot ") || url.pathExtension.lowercased() == "png" { return .screenshot }
        if name.hasPrefix("Recording ") { return .recording }
        if name.hasPrefix("Replay ") { return .replay }
        if let kind = ClipTags.get(url, .kind).flatMap(Kind.init(tag:)) { return kind }
        return .app
    }

    /// Renamed in the overlay ("insane clutch"): shown by its name, and kept by auto-cleanup.
    var isRenamed: Bool { ClipTags.get(url, .kind) != nil }
    var isVideo: Bool { kind != .screenshot }
    var isFavorite: Bool { ClipTags.get(url, .favorite) != nil }

    /// "Replay 22.19.19", "Roblox 16.53.58 (trimmed)": the kind or app, and the time from the file name.
    var displayName: String {
        let base = url.deletingPathExtension().lastPathComponent
        guard !isRenamed, let r = base.range(of: " at ") else { return base }
        return "\(kind == .screenshot ? (appName ?? "Screenshot") : title) \(base[r.upperBound...])"
    }

    var title: String {
        if isRenamed { return url.deletingPathExtension().lastPathComponent }
        return switch kind {
        case .replay: "Replay"
        case .recording: "Recording"
        case .screenshot: appName.map { "\($0) screenshot" } ?? "Screenshot"
        case .app: appName ?? "Clip"
        }
    }
    var icon: String {
        switch kind {
        case .replay: "gobackward"
        case .recording: "record.circle"
        case .screenshot: "camera"
        case .app: "gamecontroller.fill"
        }
    }
    @MainActor var tint: Color {
        switch kind {
        case .replay: Theme.replay
        case .recording: Theme.record
        case .screenshot: Theme.screenshot
        case .app: Theme.accent
        }
    }
}

/// The most recent clips, with thumbnails, lengths and sizes loaded in the background.
@MainActor
final class ClipLibrary: ObservableObject {
    static let shared = ClipLibrary()
    /// How many clips are kept: enough for the Sidebar's "Earlier" list, or all of them while "View all" is open.
    nonisolated static let limit = 12
    @Published var showAll = false { didSet { if showAll != oldValue { refresh() } } }
    /// How many clips there are (of the chosen game), shown or not.
    @Published private(set) var total = 0

    @Published private(set) var items: [ClipItem] = []
    @Published private(set) var thumbs: [URL: NSImage] = [:]
    @Published private(set) var durations: [URL: Double] = [:]
    @Published private(set) var sizes: [URL: CGSize] = [:]
    /// "H.264", "HEVC", "PNG"…
    @Published private(set) var codecs: [URL: String] = [:]
    /// The games clips were saved from, most recent first, and whether some clips aren't from any game.
    @Published private(set) var games: [String] = []
    @Published private(set) var hasOther = false
    /// Which game's clips to show: nil for all, `ClipLibrary.other` for clips without a game.
    @Published var gameFilter: String? { didSet { if gameFilter != oldValue { refresh() } } }
    nonisolated static let other = "\u{0}other"
    nonisolated static let favoritesOnly = "\u{0}favorites"
    /// The starred clips, for the gallery's badges and filter.
    @Published private(set) var favorites: Set<URL> = []
    /// Clips here that share their footage with another one.
    @Published private(set) var twins: [URL: ClipTwin] = [:]
    private var scan: Task<Void, Never>?
    private var loaded: [URL: Date] = [:] // file date the metadata was loaded for

    func refreshIfShown() { if OverlayController.shared.isVisible { refresh() } }

    func refresh() {
        let dir = Settings.shared.outputDirectory
        let busy = Controller.shared.router.recorder?.url // still being written
        let prefixes = Settings.shared.appPrefixes
        let filter = gameFilter
        let limit = showAll ? Int.max : Self.limit
        scan?.cancel()
        scan = Task {
            let found = await Task.detached(priority: .userInitiated) {
                ClipLibrary.recent(in: dir, excluding: busy, appPrefixes: prefixes, game: filter, limit: limit)
            }.value
            guard !Task.isCancelled else { return }
            items = found.items
            total = found.total
            games = found.games
            hasOther = found.hasOther
            favorites = found.favorites
            twins = found.twins
            let gone = switch filter {
            case nil, Self.other?: false
            case Self.favoritesOnly?: found.favorites.isEmpty
            case let game?: !found.games.contains(game)
            }
            if gone { gameFilter = nil } // its last clip is gone
            for item in found.items where loaded[item.url] != item.date {
                await load(item)
                guard !Task.isCancelled else { return }
            }
        }
    }

    /// The newest clips (of one game, with `game`), and every game the folder has clips of.
    nonisolated static func recent(in dir: URL, excluding busy: URL?, appPrefixes: [String] = [],
                                   game: String? = nil, limit: Int = ClipLibrary.limit)
        -> (items: [ClipItem], games: [String], hasOther: Bool, total: Int, favorites: Set<URL>, twins: [URL: ClipTwin]) {
        let keys: [URLResourceKey] = [.creationDateKey, .contentModificationDateKey, .isRegularFileKey]
        guard let files = try? FileManager.default.contentsOfDirectory(
            at: dir, includingPropertiesForKeys: keys, options: [.skipsHiddenFiles]) else { return ([], [], false, 0, [], [:]) }
        let skip = busy?.standardizedFileURL
        let all = files.compactMap { url -> ClipItem? in
            guard Cleanup.isRewindFile(url.lastPathComponent, appPrefixes: appPrefixes) || ClipTags.get(url, .kind) != nil,
                  url.standardizedFileURL != skip,
                  let v = try? url.resourceValues(forKeys: Set(keys)), v.isRegularFile == true else { return nil }
            return ClipItem(url: url, date: v.creationDate ?? v.contentModificationDate ?? .distantPast)
        }
        .sorted { $0.date > $1.date }
        var games: [String] = []
        var hasOther = false
        for item in all {
            if let g = item.game { if !games.contains(g) { games.append(g) } } else { hasOther = true }
        }
        let favorites = Set(all.filter(\.isFavorite).map(\.url))
        var shown = game.map { g in
            all.filter { g == other ? $0.game == nil : g == favoritesOnly ? favorites.contains($0.url) : $0.game == g }
        } ?? all
        // View all puts favourites first; the short lists stay newest first, so a new clip is never pushed out.
        if limit == .max { shown = shown.filter { favorites.contains($0.url) } + shown.filter { !favorites.contains($0.url) } }
        let items = Array(shown.prefix(limit))
        let spans = all.compactMap { c in ClipTags.get(c.url, .span).flatMap(ClipSpan.init).map { (c, $0) } }
        let bySpan = Dictionary(spans.map { ($0.0.url, $0.1) }, uniquingKeysWith: { a, _ in a })
        var twins: [URL: ClipTwin] = [:]
        for c in items { if let s = bySpan[c.url] { twins[c.url] = ClipTwin.of(c, s, among: spans) } }
        return (items, games, hasOther, shown.count, favorites, twins)
    }

    private func load(_ item: ClipItem) async {
        let url = item.url
        if item.isVideo {
            let asset = AVURLAsset(url: url)
            let duration = (try? await asset.load(.duration))?.seconds ?? 0
            durations[url] = duration
            if let track = try? await asset.loadTracks(withMediaType: .video).first,
               let (size, transform) = try? await track.load(.naturalSize, .preferredTransform) {
                let r = CGRect(origin: .zero, size: size).applying(transform)
                sizes[url] = CGSize(width: abs(r.width), height: abs(r.height))
                if let format = try? await track.load(.formatDescriptions).first {
                    codecs[url] = Self.codecName(CMFormatDescriptionGetMediaSubType(format))
                }
            }
            let gen = AVAssetImageGenerator(asset: asset)
            gen.appliesPreferredTrackTransform = true
            gen.maximumSize = CGSize(width: 360, height: 360)
            gen.requestedTimeToleranceAfter = CMTime(seconds: 1, preferredTimescale: 600)
            let at = CMTime(seconds: min(1, duration / 2), preferredTimescale: 600)
            if let r = try? await gen.image(at: at) {
                thumbs[url] = NSImage(cgImage: r.image, size: .zero)
            }
        } else {
            let (image, size) = await Task.detached(priority: .userInitiated) { ClipLibrary.imageThumb(url) }.value
            if let image { thumbs[url] = NSImage(cgImage: image, size: .zero) }
            if let size { sizes[url] = size }
            codecs[url] = url.pathExtension.uppercased()
        }
        loaded[url] = item.date
    }

    nonisolated static func codecName(_ type: FourCharCode) -> String {
        switch type {
        case kCMVideoCodecType_H264: return "H.264"
        case kCMVideoCodecType_HEVC, kCMVideoCodecType_HEVCWithAlpha: return "HEVC"
        case kCMVideoCodecType_AV1: return "AV1"
        case kCMVideoCodecType_AppleProRes422, kCMVideoCodecType_AppleProRes4444, kCMVideoCodecType_AppleProRes422HQ,
             kCMVideoCodecType_AppleProRes422LT, kCMVideoCodecType_AppleProRes422Proxy: return "ProRes"
        default:
            let s = String(bytes: [24, 16, 8, 0].map { UInt8((type >> $0) & 0xFF) }, encoding: .ascii) ?? "?"
            return s.trimmingCharacters(in: .whitespaces).uppercased()
        }
    }

    /// "4m ago · 0:08 · 1600×1000 · HEVC · 11.3 MB": what's known about a clip so far.
    func details(_ item: ClipItem, ago: Bool = true) -> String {
        var parts = ago ? [timeAgo(item.date)] : []
        if let d = durations[item.url] { parts.append(formatDuration(d)) }
        if let s = sizes[item.url] { parts.append("\(Int(s.width))×\(Int(s.height))") }
        if let c = codecs[item.url] { parts.append(c) }
        if let bytes = (try? item.url.resourceValues(forKeys: [.fileSizeKey]))?.fileSize {
            parts.append(ByteCountFormatter.string(fromByteCount: Int64(bytes), countStyle: .file))
        }
        return parts.joined(separator: " · ")
    }

    nonisolated private static func imageThumb(_ url: URL) -> (CGImage?, CGSize?) {
        guard let src = CGImageSourceCreateWithURL(url as CFURL, nil) else { return (nil, nil) }
        let props = CGImageSourceCopyPropertiesAtIndex(src, 0, nil) as? [CFString: Any]
        let size = (props?[kCGImagePropertyPixelWidth] as? Int).flatMap { w in
            (props?[kCGImagePropertyPixelHeight] as? Int).map { CGSize(width: w, height: $0) }
        }
        let opts: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceThumbnailMaxPixelSize: 360,
            kCGImageSourceCreateThumbnailWithTransform: true,
        ]
        return (CGImageSourceCreateThumbnailAtIndex(src, 0, opts as CFDictionary), size)
    }

    /// Renames a clip ("insane clutch.mp4"). It stays a Rewind clip (its kind and game go with it), and
    /// auto-cleanup, which only looks for Rewind's own names, leaves it alone. Returns the new file.
    @discardableResult
    func rename(_ item: ClipItem, to name: String) -> URL? {
        let clean = name.trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: "/", with: "-").replacingOccurrences(of: ":", with: "-")
        let dir = item.url.deletingLastPathComponent(), ext = item.url.pathExtension
        guard !clean.isEmpty, !clean.hasPrefix("."), clean != item.url.deletingPathExtension().lastPathComponent else { return nil }
        var dest = dir.appendingPathComponent("\(clean).\(ext)")
        var n = 2
        while FileManager.default.fileExists(atPath: dest.path) {
            dest = dir.appendingPathComponent("\(clean) \(n).\(ext)"); n += 1
        }
        // Noted before the move, so the file carries them: a new name can't say what kind of clip it is.
        ClipTags.set(item.url, .kind, item.kind.tag)
        if let game = item.game { ClipTags.set(item.url, .game, game) }
        do {
            try FileManager.default.moveItem(at: item.url, to: dest)
        } catch {
            ClipTags.set(item.url, .kind, nil)
            Toast.error("Couldn't rename the clip", error)
            return nil
        }
        refresh()
        return dest
    }

    func toggleFavorite(_ item: ClipItem) {
        ClipTags.set(item.url, .favorite, item.isFavorite ? nil : "1")
        if item.isFavorite { favorites.insert(item.url); Backup.run() } else { favorites.remove(item.url) }
        refresh()
    }

    func trash(_ item: ClipItem) { trash([item]) }

    /// Moves clips to the Trash, with Undo on the notice.
    func trash(_ items: [ClipItem]) {
        var moved: [(from: URL, to: URL)] = []
        do {
            for item in items {
                var to: NSURL?
                try FileManager.default.trashItem(at: item.url, resultingItemURL: &to)
                if let to { moved.append((item.url, to as URL)) }
            }
        } catch {
            Toast.error("Couldn't move to the Trash", error)
        }
        refresh()
        guard !moved.isEmpty else { return }
        Toast.show("Moved to the Trash", moved.count == 1 ? moved[0].from.lastPathComponent : "\(moved.count) clips",
                   icon: "trash.fill", tint: .gray, duration: 8, button: ("Undo", { ClipLibrary.shared.restore(moved) }))
    }

    private func restore(_ moved: [(from: URL, to: URL)]) {
        do {
            for m in moved { try FileManager.default.moveItem(at: m.to, to: m.from) } // refuses to overwrite
            Toast.show(moved.count == 1 ? "Clip restored" : "\(moved.count) clips restored", nil, icon: "arrow.uturn.backward", tint: Theme.accent)
        } catch {
            Toast.error("Couldn't restore from the Trash", error)
        }
        refresh()
    }

    /// Loads one clip's thumbnail and details, for views that list clips the gallery isn't showing.
    func ensureLoaded(_ item: ClipItem) async { if loaded[item.url] != item.date { await load(item) } }
}

/// What the overlay is previewing, and the player for it.
@MainActor
final class ClipPreview: ObservableObject {
    static let shared = ClipPreview()
    @Published private(set) var item: ClipItem?
    @Published private(set) var isTrimming = false
    @Published private(set) var isSavingTrim = false
    /// Trim's "Save as": Original (no re-encode) or a new encode, and its quality 0–100. Remembered between uses.
    @Published var exportFormat: ExportFormat = ExportFormat(rawValue: UserDefaults.standard.string(forKey: "exportFormat") ?? "") ?? .original {
        didSet { UserDefaults.standard.set(exportFormat.rawValue, forKey: "exportFormat") }
    }
    /// The add-on Trim saves with instead, by id.
    @Published var exportAddon: String? = UserDefaults.standard.string(forKey: "exportAddon") {
        didSet { UserDefaults.standard.set(exportAddon, forKey: "exportAddon") }
    }
    var saveWith: Addon? { AddonStore.shared.trimAddons.first { $0.id == exportAddon } }
    /// Back to Original when what was picked isn't installed any more.
    func checkSaveAs() {
        if saveWith == nil { exportAddon = nil }
        if !AddonStore.shared.formats.contains(exportFormat) { exportFormat = .original }
    }
    @Published var exportQuality: Int = UserDefaults.standard.object(forKey: "exportQuality") as? Int ?? 65 {
        didSet { UserDefaults.standard.set(exportQuality, forKey: "exportQuality") }
    }
    /// 0…1 while converting, nil otherwise.
    @Published private(set) var convertProgress: Double?
    /// Trim's Sound row: the clip's sounds, and which are switched on (see SoundTracks.sources).
    @Published private(set) var sounds: [ClipSound] = []
    @Published private(set) var soundsOn: Set<Int> = [] { didSet { playChosenSounds() } }
    private var soundNames: [String] = []
    /// Percent per sound track, 100 (as recorded) when missing.
    @Published var soundVolumes: [Int: Int] = [:] { didSet { playChosenSounds() } }
    /// The keys and clicks noted during the clip, and whether to draw them on what Trim saves.
    @Published private(set) var inputs: InputTrack?
    @Published var drawInputs = false
    /// Whether to blur what Trim saves (Settings → Add-ons → Motion blur). Remembered while Rewind is open.
    @Published var addBlur = false
    /// What's being done to the clip that `convertProgress` is about.
    @Published private(set) var converting = ""
    /// Blurring or converting, which can be stopped by cancelling it.
    @Published private(set) var conversion: Task<Void, Never>?
    /// The parts of the clip that were also saved as replays.
    @Published private(set) var marks: ClipMarks?

    /// While trimming, the player plays the sounds that are switched on at their volumes, like the saved clip will.
    private func playChosenSounds() {
        guard let current = player.currentItem else { return }
        let tracks = current.tracks.filter { $0.assetTrack?.mediaType == .audio }
        guard isTrimming, let choice = soundChoice else {
            for (i, t) in tracks.enumerated() { t.isEnabled = i == 0 } // only a clip's own sound plays by itself
            current.audioMix = nil
            return
        }
        for (i, t) in tracks.enumerated() { t.isEnabled = choice.contains(i) }
        let mix = AVMutableAudioMix()
        mix.inputParameters = choice.compactMap { i in
            guard tracks.indices.contains(i) else { return nil }
            let p = AVMutableAudioMixInputParameters(track: tracks[i].assetTrack)
            p.setVolume(Float(soundVolumes[i, default: 100]) / 100, at: .zero)
            return p
        }
        current.audioMix = mix
    }
    /// nil keeps the clip's sound as recorded, empty saves none, several are mixed into one.
    var soundChoice: [Int]? { sounds.isEmpty ? nil : SoundTracks.choose(sounds, on: soundsOn, volumes: soundVolumes) }

    /// Renaming the selected clip: the text being typed.
    @Published private(set) var renaming = false
    @Published var renameText = ""

    func beginRename() {
        guard let item, !isTrimming, !isSavingTrim else { return }
        renameText = item.isRenamed ? item.title : item.displayName
        renaming = true
        OverlayState.shared.capturingKeys = true // Space, arrows and Esc go to the text field
    }

    func endRename(save: Bool) {
        guard renaming else { return }
        renaming = false
        OverlayState.shared.capturingKeys = false
        guard save, let item, let dest = ClipLibrary.shared.rename(item, to: renameText) else { return }
        // Same clip, new name: keep the player where it was.
        let time = player.currentTime(), playing = player.timeControlStatus != .paused
        let date = item.date
        self.item = ClipItem(url: dest, date: date)
        if item.isVideo {
            player.replaceCurrentItem(with: AVPlayerItem(url: dest))
            player.seek(to: time, toleranceBefore: .zero, toleranceAfter: .zero)
            if playing { player.play() }
        }
    }

    func toggleSound(_ track: Int) {
        if soundsOn.contains(track) { soundsOn.remove(track) } else { soundsOn.insert(track) }
    }

    private func loadSounds(_ url: URL) {
        sounds = []
        soundsOn = []
        soundNames = []
        soundVolumes = [:]
        Task {
            let names = await SoundTracks.names(of: url)
            guard self.item?.url == url else { return }
            soundNames = names
            sounds = SoundTracks.sources(names)
            soundsOn = Set(sounds.filter(\.on).map(\.track))
        }
    }

    /// Runs `work` on a hidden copy of `source` with only the chosen sound, removed afterwards.
    fileprivate static func withSound(_ choice: [Int], names: [String], volumes: [Int: Int], of source: URL,
                                      _ work: (URL) async throws -> Void) async throws {
        let tmp = source.deletingLastPathComponent().appendingPathComponent(".sound-\(UUID().uuidString).\(source.pathExtension)")
        defer { try? FileManager.default.removeItem(at: tmp) }
        try await SoundTracks.rewrite(source, to: tmp, plan: SoundTracks.plan(for: choice, names: names), volumes: volumes)
        try await work(tmp)
    }
    let player = AVPlayer()
    weak var playerView: AVPlayerView?

    func open(_ item: ClipItem, play: Bool = true) {
        if self.item == item { if play { togglePlay() }; return }
        endRename(save: false)
        isTrimming = false
        self.item = item
        marks = item.isVideo ? ClipTags.get(item.url, .marks).flatMap(ClipMarks.init) : nil
        if item.isVideo {
            player.replaceCurrentItem(with: AVPlayerItem(url: item.url))
            if play { player.play() }
        } else {
            player.replaceCurrentItem(with: nil)
        }
    }

    func open(url: URL) {
        let date = (try? url.resourceValues(forKeys: [.creationDateKey]).creationDate) ?? Date()
        open(ClipItem(url: url, date: date))
    }

    func close() {
        endRename(save: false)
        isTrimming = false // a pending trim is ignored once the item changes
        player.pause()
        player.replaceCurrentItem(with: nil)
        item = nil
    }

    /// Loads the newest clip, paused, when nothing is selected or the selection was removed.
    func selectNewestIfNeeded() {
        let items = ClipLibrary.shared.items
        if let item, items.contains(item) { return }
        if let first = items.first { open(first, play: false) } else { close() }
    }

    func togglePlay() {
        guard player.currentItem != nil else { return }
        if player.timeControlStatus == .paused {
            // Start over if it ended.
            if let item = player.currentItem, item.currentTime() >= item.duration { player.seek(to: .zero) }
            player.play()
        } else {
            player.pause()
        }
    }

    func step(_ frames: Int) {
        player.pause()
        player.currentItem?.step(byCount: frames)
    }

    // MARK: Trimming

    var canTrim: Bool { item?.isVideo == true && !isTrimming && !isSavingTrim && playerView?.canBeginTrimming == true }

    /// Shows the player's trim bar; on "Trim", saves the chosen part as a new file next to the original.
    func beginTrim() {
        guard canTrim, let view = playerView, let source = item else { return }
        player.pause()
        loadSounds(source.url)
        inputs = ClipTags.get(source.url, .inputs).flatMap(InputTrack.init)
        drawInputs = false
        isTrimming = true
        view.window?.makeFirstResponder(view) // so Return / Esc go to the trim bar
        view.beginTrimming { [weak self] result in
            MainActor.assumeIsolated {
                guard let self else { return }
                self.isTrimming = false
                self.playChosenSounds()
                guard result == .okButton, self.item == source, let current = self.player.currentItem else { return }
                let start = current.reversePlaybackEndTime.isValid ? current.reversePlaybackEndTime : .zero
                let end = current.forwardPlaybackEndTime.isValid ? current.forwardPlaybackEndTime : current.duration
                guard end > start else { return }
                self.saveTrim(source, range: CMTimeRange(start: start, end: end))
            }
        }
        // AVKit keeps Trim greyed out until something moves; a hair off the end counts, so the whole clip can be saved too.
        // Off the last end, not the clip's: after Stop it's the same clip again, and the same end wouldn't count as moving.
        if let current = player.currentItem, current.duration.isNumeric {
            let end = current.forwardPlaybackEndTime.isValid ? current.forwardPlaybackEndTime : current.duration
            current.forwardPlaybackEndTime = end - CMTime(value: 1, timescale: 1000)
        }
    }

    private func saveTrim(_ source: ClipItem, range: CMTimeRange) {
        checkSaveAs()
        let format = exportFormat
        let choice = soundChoice, names = soundNames, volumes = soundVolumes
        if let addon = saveWith { save(source, range: range, with: addon); return }
        let keys = drawInputs ? inputs.map { InputOverlay(track: $0, keys: Settings.shared.inputKeys, place: Settings.shared.inputPlace) } : nil
        let blur = addBlur && Settings.shared.blur && BlurDownload.shared.installed ? Settings.shared.blurNow : nil
        if keys != nil || blur != nil {
            Task {
                // Changing the picture means re-encoding: "Original" keeps the clip's own format and bitrate.
                let same = await SoundTracks.isHEVC(source.url) ? ExportFormat.hevc : .h264
                convert(source, range: range, format: format == .original ? same : format, sound: choice, names: names, volumes: volumes,
                        inputs: keys, blur: blur, original: format == .original)
            }
            return
        }
        if format != .original { convert(source, range: range, format: format, sound: choice, names: names, volumes: volumes); return }
        isSavingTrim = true
        let dest = ClipTrimmer.outputURL(for: source.url)
        Task {
            do {
                if let choice {
                    try await Self.withSound(choice, names: names, volumes: volumes, of: source.url) { try await ClipTrimmer.trim($0, range: range, to: dest) }
                } else {
                    try await ClipTrimmer.trim(source.url, range: range, to: dest)
                }
                ClipTags.copy(from: source.url, to: dest, range: range.start.seconds...range.end.seconds)
                isSavingTrim = false
                ClipLibrary.shared.refresh()
                if self.item == source { open(url: dest) }
                Toast.show("Trimmed clip saved", "\(formatDuration(range.duration.seconds)) · \(dest.lastPathComponent)",
                           icon: "scissors", tint: Theme.accent) { OverlayController.shared.show(preview: dest) }
            } catch {
                isSavingTrim = false
                Toast.error("Couldn't trim the clip", error)
            }
        }
    }
}

/// Cuts a time range out of a clip without re-encoding (like ffmpeg's -c copy).
enum ClipTrimmer {
    /// "Replay … (trimmed).mp4", "(HEVC)", "(trimmed, H.264)", or with " 2" etc. if that exists.
    static func outputURL(for source: URL, label: String = "trimmed", ext: String? = nil) -> URL {
        let dir = source.deletingLastPathComponent()
        let ext = ext ?? (source.pathExtension.isEmpty ? "mp4" : source.pathExtension)
        let base = source.deletingPathExtension().lastPathComponent
        var url = dir.appendingPathComponent("\(base) (\(label)).\(ext)")
        var n = 2
        while FileManager.default.fileExists(atPath: url.path) {
            url = dir.appendingPathComponent("\(base) (\(label) \(n)).\(ext)"); n += 1
        }
        return url
    }

    static func trim(_ source: URL, range: CMTimeRange, to dest: URL) async throws {
        let asset = AVURLAsset(url: source)
        guard let export = AVAssetExportSession(asset: asset, presetName: AVAssetExportPresetPassthrough) else {
            throw RewindError("This clip can't be trimmed.")
        }
        export.timeRange = range
        export.shouldOptimizeForNetworkUse = true
        // Write to a hidden temp name first, so a half-written file never shows up as a clip.
        let tmp = dest.deletingLastPathComponent().appendingPathComponent(".trimming-\(UUID().uuidString).\(dest.pathExtension)")
        defer { try? FileManager.default.removeItem(at: tmp) }
        try await export.export(to: tmp, as: dest.pathExtension.lowercased() == "mov" ? .mov : .mp4)
        try FileManager.default.moveItem(at: tmp, to: dest)
    }
}

extension ClipPreview {
    /// Re-encodes the trimmed range (or the whole clip, if the handles weren't moved) into a new file.
    fileprivate func convert(_ source: ClipItem, range: CMTimeRange, format: ExportFormat, sound: [Int]?, names: [String], volumes: [Int: Int],
                             inputs: InputOverlay? = nil, blur: BlurPreset? = nil, original: Bool = false) {
        isSavingTrim = true
        convertProgress = 0
        converting = blur != nil ? "Blurring" : inputs != nil ? "Drawing your keys" : "Converting to \(format.label)"
        let quality = original ? 100 : exportQuality
        conversion = Task {
            defer { conversion = nil }
            let duration = (try? await AVURLAsset(url: source.url).load(.duration).seconds) ?? range.duration.seconds
            let whole = range.start.seconds < 0.05 && range.end.seconds > duration - 0.05
            let dest = ClipTrimmer.outputURL(for: source.url, label: ((whole ? [] : ["trimmed"]) + (original ? [] : [format.label])
                + (inputs != nil ? ["keys"] : []) + (blur != nil ? ["blur"] : [])).joined(separator: ", "))
            do {
                let speed = blur?.speed ?? 1
                // At another speed the new clip is its own length, so everything counts from its start.
                let part = speed == 1 ? range : CMTimeRange(start: .zero, duration: CMTime(seconds: range.duration.seconds / speed, preferredTimescale: 60000))
                let keys = speed == 1 ? inputs : inputs.map { InputOverlay(track: $0.track.paced(from: range.start.seconds, speed: speed), keys: $0.keys, place: $0.place) }
                let convert = { (from: URL, picture: URL?, sound: URL?, done: Double) in
                    try await ClipConverter.convert(from, range: part, format: format, quality: quality, to: dest, inputs: keys, picture: picture, sound: sound) { p in
                        ClipPreview.shared.convertProgress = done + p * (1 - done)
                    }
                }
                let run = { (from: URL) in
                    guard let blur else { return try await convert(from, nil, nil, 0) }
                    try await F0eBlur.render(source.url, range: range, preset: blur, heard: from, progress: { ClipPreview.shared.convertProgress = $0 * 0.9 }) {
                        try await convert(from, $0, $1, 0.9)
                    }
                }
                if let sound { try await Self.withSound(sound, names: names, volumes: volumes, of: source.url, run) } else { try await run(source.url) }
                ClipTags.copy(from: source.url, to: dest, range: range.start.seconds...range.end.seconds, inputs: inputs == nil && speed == 1)
                if speed != 1 { ClipTags.set(dest, .marks, nil) } // their times are off now
                isSavingTrim = false
                convertProgress = nil
                ClipLibrary.shared.refresh()
                if self.item == source { open(url: dest) }
                let size = { (u: URL) in Int64((try? u.resourceValues(forKeys: [.fileSizeKey]))?.fileSize ?? 0) }
                let fmt = { ByteCountFormatter.string(fromByteCount: $0, countStyle: .file) }
                Toast.show("Saved as \(format.label)",
                           "\(fmt(size(dest))) (was \(fmt(size(source.url)))) · \(dest.lastPathComponent)",
                           icon: "arrow.triangle.2.circlepath", tint: Theme.accent) { OverlayController.shared.show(preview: dest) }
            } catch {
                isSavingTrim = false
                convertProgress = nil
                if Task.isCancelled { return }
                Toast.error("Couldn't convert the clip", error)
            }
        }
    }
}

extension ClipPreview {
    fileprivate func save(_ source: ClipItem, range: CMTimeRange, with addon: Addon) {
        isSavingTrim = true
        convertProgress = 0
        converting = addon.name
        let dest = ClipTrimmer.outputURL(for: source.url, label: addon.label, ext: addon.extension)
        Task {
            do {
                try await AddonProgram.run(addon, on: source.url, range: range, to: dest) { ClipPreview.shared.convertProgress = $0 }
                AddonStore.saved(addon, dest)
                ClipLibrary.shared.refresh()
            } catch { Toast.error("\(addon.name) didn't work", error) }
            isSavingTrim = false
            convertProgress = nil
        }
    }
}

// MARK: - Views

/// Right pane: the selected clip (newest by default) in a player, with Trim / Finder / Trash, and the
/// recent clips underneath.
struct ClipPane: View {
    let close: () -> Void
    /// Fixed width (Tiles); nil uses Settings → Player size.
    var fixedWidth: CGFloat? = nil
    /// Screen space the rest of the layout takes beside / above the pane, so the pane always fits.
    var reservedWidth: CGFloat = 0
    var reservedHeight: CGFloat = 0
    var showsClose = true
    @ObservedObject private var sharer = ClipSharer.shared
    @ObservedObject private var addons = AddonStore.shared
    @ObservedObject private var lib = ClipLibrary.shared
    @ObservedObject private var preview = ClipPreview.shared
    @ObservedObject private var settings = Settings.shared
    @Environment(\.squareChrome) private var square

    private var screen: CGSize { NSScreen.main?.visibleFrame.size ?? CGSize(width: 1440, height: 900) }

    /// Player width: fixed, or from Settings, kept on screen.
    private var width: CGFloat {
        if let fixedWidth { return fixedWidth }
        let room = screen.width - reservedWidth - Theme.s(90)
        return min(Theme.s(settings.playerSize), max(room, Theme.s(Theme.playerSizeRange.lowerBound)))
    }
    private let gap = Theme.s(7)
    /// Thumbnails keep one size whatever the player size.
    private let thumbW = Theme.s(88)

    var body: some View {
        let item = preview.item
        VStack(alignment: .leading, spacing: Theme.s(10)) {
            HStack(spacing: Theme.s(5)) {
                if let item {
                    Image(systemName: item.icon).foregroundStyle(item.tint).font(Theme.font(13, .semibold))
                    VStack(alignment: .leading, spacing: 0) {
                        HStack(spacing: Theme.s(5)) {
                            ClipTitle(item: item, font: Theme.font(13, .semibold), text: item.title)
                            StarButton(item: item, size: Theme.s(11))
                        }
                        Text(lib.details(item)).font(Theme.font(10.5)).foregroundStyle(Theme.muted).lineLimit(1)
                        TwinLink(item: item).font(Theme.font(10.5)).foregroundStyle(Theme.muted)
                    }
                } else {
                    Text("Recent clips").font(Theme.font(13, .semibold))
                }
                Spacer(minLength: Theme.s(8))
                if let item {
                    if item.isVideo {
                        Chip(title: preview.isSavingTrim ? "Saving…" : "Trim", icon: "scissors") { preview.beginTrim() }
                            .disabled(preview.isTrimming || preview.isSavingTrim)
                            .opacity(preview.isTrimming || preview.isSavingTrim ? 0.5 : 1)
                    }
                    Chip(title: sharer.busy == item.url ? "\(Int(sharer.progress * 100))%" : nil, icon: "doc.on.clipboard") { sharer.copy(item.url) }
                        .help("Copy to paste into Discord or anywhere")
                    if item.isVideo {
                        ForEach(addons.clipAddons) { a in
                            Chip(title: addons.percent(a, for: item.url), icon: a.symbol) { addons.run(a, on: item.url) }.help("\(a.label): \(a.description)")
                        }
                    }
                    if item.isVideo {
                        Chip(title: nil, icon: "camera") { preview.saveFrame() }.help("Save this frame as a picture")
                    }
                    Chip(title: nil, icon: "pencil") { preview.beginRename() }.help("Rename")
                    Chip(title: nil, icon: "folder") { let url = item.url; close(); reveal(url) }.help("Show in Finder")
                    Chip(title: nil, icon: "trash") { preview.close(); lib.trash(item) }.help("Move to Trash")
                }
                if showsClose { CircleButton(icon: "xmark", action: close).help("Close (Esc)") }
            }

            ZStack {
                Color.black
                if let item {
                    if item.isVideo {
                        MarkedPlayer()
                    } else if let image = NSImage(contentsOf: item.url) {
                        Image(nsImage: image).resizable().interpolation(.high).aspectRatio(contentMode: .fit)
                    }
                } else {
                    VStack(spacing: Theme.s(6)) {
                        Image(systemName: "film.stack").font(.system(size: Theme.s(26))).foregroundStyle(Theme.muted)
                        Text("Clips and screenshots you save show up here.")
                            .font(Theme.font(11.5)).foregroundStyle(Theme.muted)
                    }
                }
            }
            .frame(width: width, height: mediaHeight(item))
            .clipShape(RoundedRectangle(cornerRadius: square ? 0 : Theme.s(12), style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: square ? 0 : Theme.s(12), style: .continuous).strokeBorder(Theme.line))

            if item?.isVideo == true, preview.isTrimming || preview.convertProgress != nil {
                SaveAsRow()
            } else {
                HStack {
                    Text(item?.isVideo == true ? "Space to play or pause · ← → to step a frame" : " ")
                        .font(Theme.font(10)).foregroundStyle(Theme.muted).lineLimit(1)
                    Spacer()
                }
            }

            GameFilter().frame(width: width, alignment: .leading)
            if !lib.items.isEmpty {
                let fits = max(1, Int((width + gap) / (thumbW + gap)))
                HStack(spacing: gap) {
                    ForEach(lib.items.prefix(fits)) { ClipThumb(item: $0, width: thumbW, selected: $0 == item) }
                    Spacer(minLength: 0)
                }
                .frame(width: width, alignment: .leading)
            }
        }
        .onAppear(perform: preview.selectNewestIfNeeded)
        .onChange(of: lib.items) { preview.selectNewestIfNeeded() }
    }

    /// Height for the pane's fixed width, following the clip's aspect ratio within a sane range.
    private func mediaHeight(_ item: ClipItem?) -> CGFloat {
        let natural = item.flatMap { lib.sizes[$0.url] } ?? CGSize(width: 16, height: 9)
        let aspect = natural.width > 0 && natural.height > 0 ? natural.width / natural.height : 16 / 9
        // Room left after the rest of the layout, the pane's header, hint line and thumbnails.
        let room = screen.height - reservedHeight - Theme.s(150) - thumbW * 9 / 16
        return max(min(max(width / aspect, width * 9 / 21), width * 3 / 4, room), Theme.s(140))
    }
}

private struct ClipThumb: View {
    let item: ClipItem
    let width: CGFloat
    let selected: Bool
    @Environment(\.squareChrome) private var square
    @ObservedObject private var lib = ClipLibrary.shared
    @State private var hover = false

    var body: some View {
        let height = width * 9 / 16
        let shape = RoundedRectangle(cornerRadius: square ? 0 : Theme.s(7), style: .continuous)
        Button { ClipPreview.shared.open(item) } label: {
            VStack(alignment: .leading, spacing: Theme.s(4)) {
                ZStack {
                    Color.white.opacity(0.06)
                    if let thumb = lib.thumbs[item.url] {
                        Image(nsImage: thumb).resizable().aspectRatio(contentMode: .fill)
                    } else {
                        Image(systemName: item.icon).font(.system(size: Theme.s(14))).foregroundStyle(Theme.muted)
                    }
                    if hover && !selected {
                        Color.black.opacity(0.3)
                        Image(systemName: item.isVideo ? "play.fill" : "eye.fill")
                            .font(.system(size: Theme.s(14), weight: .bold))
                    }
                }
                .frame(width: width, height: height)
                .clipShape(shape)
                .overlay(shape.strokeBorder(selected ? item.tint : (hover ? item.tint.opacity(0.6) : Theme.line),
                                            lineWidth: selected ? Theme.s(1.5) : 1))
                .overlay(alignment: .topLeading) {
                    Image(systemName: item.icon).font(.system(size: Theme.s(7.5), weight: .bold))
                        .foregroundStyle(item.tint)
                        .padding(Theme.s(3))
                        .background(Circle().fill(.black.opacity(0.55)))
                        .padding(Theme.s(3))
                }
                .overlay(alignment: .topTrailing) { FavoriteBadge(url: item.url) }
                .overlay(alignment: .bottomTrailing) {
                    if let d = lib.durations[item.url] {
                        Text(formatDuration(d)).font(Theme.mono(8, .bold))
                            .padding(.horizontal, Theme.s(3.5)).padding(.vertical, Theme.s(1))
                            .background(Capsule().fill(.black.opacity(0.6)))
                            .padding(Theme.s(3))
                    }
                }
                Text(timeAgo(item.date)).font(Theme.font(9.5)).foregroundStyle(selected ? .white : Theme.muted).lineLimit(1)
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .overlay(DragOut(url: item.url) { ClipPreview.shared.open(item) })
        .onHover { h in withAnimation(.easeOut(duration: 0.12)) { hover = h } }
        .help(item.url.lastPathComponent)
    }
}

/// Under the player while trimming: what to save the trimmed part as, and how hard to compress it.
struct SaveAsRow: View {
    @ObservedObject private var preview = ClipPreview.shared
    @ObservedObject private var blurAddon = BlurDownload.shared
    @ObservedObject private var settings = Settings.shared
    @ObservedObject private var addons = AddonStore.shared
    @Environment(\.squareChrome) private var square

    var body: some View {
        VStack(alignment: .leading, spacing: Theme.s(6)) {
            if let p = preview.convertProgress {
                HStack(spacing: Theme.s(8)) {
                    ProgressView(value: p).tint(Theme.accent).frame(maxWidth: .infinity)
                    Text("\(preview.converting)… \(Int(p * 100))%")
                        .font(Theme.font(10.5)).foregroundStyle(.secondary).monospacedDigit()
                    if let conversion = preview.conversion {
                        Chip(title: "Stop", icon: "xmark") { conversion.cancel() }.help("Stop without saving. The original clip stays as it is.")
                    }
                }
            } else {
                // One line when there's room; in narrow layouts the slider drops to its own line.
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: Theme.s(8)) {
                        formats
                        quality
                        Spacer(minLength: 0)
                    }
                    VStack(alignment: .leading, spacing: Theme.s(6)) {
                        HStack(spacing: Theme.s(8)) { formats; Spacer(minLength: 0) }
                        HStack(spacing: Theme.s(8)) { quality }
                    }
                }
                if preview.saveWith == nil {
                    if !preview.sounds.isEmpty { soundRow }
                    ForEach(preview.sounds.filter { preview.soundsOn.contains($0.track) }) { volumeRow($0) }
                    if preview.inputs != nil { keysRow }
                    if settings.blur { blurRow }
                }
                Text(preview.saveWith != nil
                     ? "Drag the handles around \(preview.saveWith?.maxSeconds.map { "up to \(Int($0)) seconds" } ?? "the part you want"), then click Trim. The original is kept."
                     : settings.blur && preview.addBlur && blurAddon.installed
                     ? "Drag the yellow handles, then click Trim. Blurring takes a while, about 10 seconds for each second of a big clip; the original is kept."
                     : preview.drawInputs && preview.exportFormat == .original
                     ? "Drag the yellow handles, then click Trim. Drawing the keys re-encodes the video at its own quality; the original is kept."
                     : preview.exportFormat == .original
                     ? "Drag the yellow handles, then click Trim. Saves without re-encoding; the original is kept."
                     : "Drag the handles (or leave them at the ends for the whole clip), then click Trim. Re-encodes into a new file; the original is kept.")
                    .font(Theme.font(9.5)).foregroundStyle(.secondary).lineLimit(2)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private var formats: some View {
        HStack(spacing: Theme.s(8)) {
            Text("Save as").font(Theme.font(10.5, .semibold)).foregroundStyle(.secondary).lineLimit(1)
                .frame(width: labelWidth, alignment: .leading)
            HStack(spacing: Theme.s(3)) {
                ForEach(addons.formats) { f in formatButton(f) }
                ForEach(addons.trimAddons) { a in
                    pill(a.label, on: preview.saveWith == a) { preview.exportAddon = a.id }.help(a.description)
                }
            }
        }
    }

    @ViewBuilder private var quality: some View {
        if preview.saveWith == nil, preview.exportFormat.codecType != nil {
            Slider(value: Binding(get: { Double(preview.exportQuality) },
                                  set: { preview.exportQuality = Int($0.rounded()) }), in: 0...100)
                .tint(Theme.accent).controlSize(.small).frame(minWidth: Theme.s(90))
            Text(ClipConverter.word(for: preview.exportQuality))
                .font(Theme.font(10.5, .semibold)).lineLimit(1).fixedSize()
        }
    }

    /// "Save as" and "Sound" are as wide as each other, so the chips after them line up.
    private var labelWidth: CGFloat { Theme.s(44) }

    private var soundRow: some View {
        HStack(alignment: .top, spacing: Theme.s(8)) {
            Text("Sound").font(Theme.font(10.5, .semibold)).foregroundStyle(.secondary).lineLimit(1)
                .frame(width: labelWidth, alignment: .leading).padding(.top, Theme.s(3))
            FlowLayout(spacing: Theme.s(4)) {
                ForEach(preview.sounds) { soundChip($0) }
                Text(soundNote).font(Theme.font(9.5)).foregroundStyle(.secondary).padding(.leading, Theme.s(2)).padding(.vertical, Theme.s(3.5))
            }
        }
    }

    private var soundNote: String {
        switch preview.soundChoice {
        case nil: "as recorded"
        case let c? where c.isEmpty: "no sound"
        case let c? where c.contains { preview.soundVolumes[$0, default: 100] != 100 }: "volume changed"
        case let c? where c.count == 1: "only this"
        default: "mixed when saved"
        }
    }

    /// How loud one switched-on sound is in the saved clip: 0 to 200%, snapping to 100.
    private func volumeRow(_ s: ClipSound) -> some View {
        let value = preview.soundVolumes[s.track, default: 100]
        return HStack(spacing: Theme.s(8)) {
            Text(s.name).font(Theme.font(9.5)).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                .frame(width: labelWidth, alignment: .leading)
            Slider(value: Binding(get: { Double(value) }, set: { v in
                let percent = Int((v / 5).rounded()) * 5
                preview.soundVolumes[s.track] = abs(percent - 100) <= 5 ? 100 : percent
            }), in: 0...200)
                .tint(Theme.accent).controlSize(.small).frame(maxWidth: Theme.s(180))
                .accessibilityLabel("\(s.name) volume")
            Text("\(value)%").font(Theme.font(10.5, .semibold)).monospacedDigit().frame(width: Theme.s(34), alignment: .trailing)
            Spacer(minLength: 0)
        }
        .help("How loud \(s.name) is in the saved clip")
    }

    private func soundChip(_ s: ClipSound) -> some View {
        let on = preview.soundsOn.contains(s.track)
        let icon = s.isMic ? (on ? "mic.fill" : "mic.slash.fill") : (on ? "speaker.wave.2.fill" : "speaker.slash.fill")
        return Button { preview.toggleSound(s.track) } label: {
            HStack(spacing: Theme.s(4)) {
                Image(systemName: icon).font(.system(size: Theme.s(8.5), weight: .semibold))
                    .foregroundStyle(on ? Theme.accent : Color.secondary)
                Text(s.name).font(Theme.font(10, .semibold)).lineLimit(1).truncationMode(.middle)
                    .strikethrough(!on).foregroundStyle(on ? Color.primary : Color.secondary)
                    .frame(maxWidth: Theme.s(110), alignment: .leading).fixedSize(horizontal: true, vertical: false)
            }
            .padding(.horizontal, Theme.s(7)).padding(.vertical, Theme.s(3))
            .background(RoundedRectangle(cornerRadius: square ? 0 : Theme.s(10)).fill(on ? Theme.accent.opacity(0.22) : Color.primary.opacity(0.05)))
            .overlay(RoundedRectangle(cornerRadius: square ? 0 : Theme.s(10)).strokeBorder(on ? Theme.accent.opacity(0.9) : Color.primary.opacity(0.15)))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(on ? "Leave \(s.name) out of the saved clip" : "Put \(s.name) in the saved clip")
    }

    private var keysRow: some View {
        HStack(spacing: Theme.s(8)) {
            Text("Keys").font(Theme.font(10.5, .semibold)).foregroundStyle(.secondary).frame(width: labelWidth, alignment: .leading)
            pill("Show keys and clicks", on: preview.drawInputs) { preview.drawInputs.toggle() }
                .help("Draws the keys and mouse buttons you pressed on the saved clip")
        }
    }

    @ViewBuilder private var blurRow: some View {
        HStack(spacing: Theme.s(8)) {
            Text("Blur").font(Theme.font(10.5, .semibold)).foregroundStyle(.secondary).frame(width: labelWidth, alignment: .leading)
            if blurAddon.installed {
                pill("Motion blur", on: preview.addBlur) { preview.addBlur.toggle() }.help("Blurs what moves in the saved clip")
            } else {
                pill(blurAddon.busy ? "Downloading…" : "Download the blur add-on (\(BlurDownload.size))", on: false) { blurAddon.install() }.disabled(blurAddon.busy)
            }
        }
        if preview.addBlur, blurAddon.installed {
            FlowLayout(spacing: Theme.s(4)) {
                ForEach(settings.blurPresets, id: \.name) { preset in
                    pill(preset.name, on: settings.blurNow.name == preset.name) { settings.blurPreset = preset.name }
                }
            }
            .padding(.leading, labelWidth + Theme.s(8))
        }
    }

    private func formatButton(_ f: ExportFormat) -> some View {
        pill(f.label, on: preview.saveWith == nil && preview.exportFormat == f) { preview.exportAddon = nil; preview.exportFormat = f }
            .help(f == .original ? "Keep the original video, no re-encoding" : "Re-encode as \(f.label)")
    }

    private func pill(_ label: String, on: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(label).font(Theme.font(10, .semibold)).lineLimit(1).fixedSize()
                .padding(.horizontal, Theme.s(7)).padding(.vertical, Theme.s(3))
                .background(RoundedRectangle(cornerRadius: square ? 0 : Theme.s(10)).fill(on ? Theme.accent.opacity(0.3) : Color.primary.opacity(0.08)))
                .overlay(RoundedRectangle(cornerRadius: square ? 0 : Theme.s(10)).strokeBorder(on ? Theme.accent : .clear))
        }
        .buttonStyle(.plain)
    }
}

/// The player, with a bar under it that shows a session's highlights when it has any.
struct MarkedPlayer: View {
    @ObservedObject private var preview = ClipPreview.shared
    @ObservedObject private var lib = ClipLibrary.shared

    var body: some View {
        VStack(spacing: 0) {
            PlayerView(player: preview.player)
            if let marks = preview.marks, let item = preview.item, !preview.isTrimming {
                Group {
                    if let length = lib.durations[item.url], length > 0 { bar(marks, length) } else { Color.clear }
                }
                .frame(height: Theme.s(22))
                .task(id: item.url) { await lib.ensureLoaded(item) }
            }
        }
    }

    private func bar(_ marks: ClipMarks, _ length: Double) -> some View {
        GeometryReader { g in
            let perSecond = g.size.width / length
            TimelineView(.periodic(from: .now, by: 0.2)) { _ in
                ZStack(alignment: .leading) {
                    Capsule().fill(.white.opacity(0.15)).frame(height: Theme.s(4))
                    ForEach(marks.parts, id: \.self) { p in
                        RoundedRectangle(cornerRadius: Theme.s(2)).fill(Theme.accent.opacity(0.75))
                            .frame(width: max(Double(p.upperBound - p.lowerBound) / 1000 * perSecond, Theme.s(3)), height: Theme.s(10))
                            .offset(x: Double(p.lowerBound) / 1000 * perSecond)
                    }
                    Rectangle().fill(.white).frame(width: Theme.s(2), height: Theme.s(14))
                        .offset(x: min(preview.player.currentTime().seconds, length) * perSecond - Theme.s(1))
                }
                .frame(maxHeight: .infinity)
            }
            .contentShape(Rectangle())
            .gesture(DragGesture(minimumDistance: 0).onChanged { drag in
                let t = marks.snap(min(max(drag.location.x / perSecond, 0), length), within: Theme.s(6) / perSecond)
                preview.player.seek(to: CMTime(seconds: t, preferredTimescale: 600), toleranceBefore: .zero, toleranceAfter: .zero)
            })
        }
        .padding(.horizontal, Theme.s(12))
        .help("Highlighted: the replays you saved. Click one to jump to it.")
    }
}

struct PlayerView: NSViewRepresentable {
    let player: AVPlayer

    func makeNSView(context: Context) -> AVPlayerView {
        let v = AVPlayerView()
        v.player = player
        ClipPreview.shared.playerView = v
        v.controlsStyle = .floating
        v.showsFrameSteppingButtons = true
        v.showsFullScreenToggleButton = false
        v.allowsPictureInPicturePlayback = false
        v.videoGravity = .resizeAspect
        return v
    }

    func updateNSView(_ v: AVPlayerView, context: Context) {
        if v.player !== player { v.player = player }
        ClipPreview.shared.playerView = v
    }
}

func timeAgo(_ date: Date, now: Date = Date()) -> String {
    let s = Int(now.timeIntervalSince(date))
    if s < 60 { return "Just now" }
    if s < 3600 { return "\(s / 60)m ago" }
    if s < 86_400 { return "\(s / 3600)h ago" }
    return "\(s / 86_400)d ago"
}

/// Lays its views out left to right, wrapping onto new lines when the row is full (the trimmer's sound chips).
struct FlowLayout: Layout {
    var spacing: CGFloat
    /// The gap between items on a line, when it isn't `spacing`.
    var across: CGFloat? = nil

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let rows = arrange(width: proposal.width ?? .infinity, subviews: subviews)
        let height = rows.last.map { $0.y + $0.height } ?? 0
        let widest = rows.map(\.width).max() ?? 0
        return CGSize(width: proposal.width ?? widest, height: height)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        for row in arrange(width: bounds.width, subviews: subviews) {
            for (i, x) in row.items {
                subviews[i].place(at: CGPoint(x: bounds.minX + x, y: bounds.minY + row.y), proposal: .unspecified)
            }
        }
    }

    private struct Row { var y: CGFloat; var height: CGFloat = 0; var width: CGFloat = 0; var items: [(Int, CGFloat)] = [] }

    private func arrange(width: CGFloat, subviews: Subviews) -> [Row] {
        var rows = [Row(y: 0)]
        for (i, view) in subviews.enumerated() {
            let size = view.sizeThatFits(.unspecified)
            if rows[rows.count - 1].width > 0, rows[rows.count - 1].width + (across ?? spacing) + size.width > width {
                let last = rows[rows.count - 1]
                rows.append(Row(y: last.y + last.height + spacing))
            }
            let x = rows[rows.count - 1].width == 0 ? 0 : rows[rows.count - 1].width + (across ?? spacing)
            rows[rows.count - 1].items.append((i, x))
            rows[rows.count - 1].width = x + size.width
            rows[rows.count - 1].height = max(rows[rows.count - 1].height, size.height)
        }
        return rows
    }
}

/// "All · Roblox · Minecraft · Other": which game's clips the gallery shows. Only there once clips come from
/// more than one game (or a filter is on).
struct GameFilter: View {
    @ObservedObject private var lib = ClipLibrary.shared
    @Environment(\.squareChrome) private var square

    var body: some View {
        let choices: [(String?, String)] = [(nil, "All")] + (lib.favorites.isEmpty ? [] : [(ClipLibrary.favoritesOnly, "★ Favourites")])
            + lib.games.map { ($0, $0) } + (lib.hasOther ? [(ClipLibrary.other, "Other")] : [])
        if choices.count > 2 || lib.gameFilter != nil {
            ScrollView(.horizontal, showsIndicators: false) {
                HStack(spacing: 4) {
                    ForEach(choices, id: \.1) { value, label in chip(label, value) }
                }
            }
        }
    }

    private func chip(_ label: String, _ value: String?) -> some View {
        let on = lib.gameFilter == value
        return Button { lib.gameFilter = value } label: {
            Text(label).font(.system(size: 11, weight: .semibold)).lineLimit(1)
                .foregroundStyle(on ? Color.primary : Color.secondary)
                .padding(.horizontal, 9).padding(.vertical, 3.5)
                .background(RoundedRectangle(cornerRadius: square ? 0 : 10).fill(on ? Theme.accent.opacity(0.25) : Color.primary.opacity(0.06)))
                .overlay(RoundedRectangle(cornerRadius: square ? 0 : 10).strokeBorder(on ? Theme.accent.opacity(0.9) : .clear))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(value == nil ? "Clips from every game" : value == ClipLibrary.other ? "Clips not from a game"
              : value == ClipLibrary.favoritesOnly ? "Starred clips" : "Only \(label) clips")
    }
}

/// Stars a clip.
struct StarButton: View {
    let item: ClipItem
    var size: CGFloat = 12
    @ObservedObject private var lib = ClipLibrary.shared

    var body: some View {
        let on = lib.favorites.contains(item.url)
        Button { lib.toggleFavorite(item) } label: {
            Image(systemName: on ? "star.fill" : "star").font(.system(size: size, weight: .semibold))
                .foregroundStyle(on ? Color.yellow : Color.secondary).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(on ? "Remove from favourites" : "Favourite: auto-cleanup and Free up space leave it alone")
    }
}

/// The star on a favourite's thumbnail.
struct FavoriteBadge: View {
    let url: URL
    @ObservedObject private var lib = ClipLibrary.shared
    var body: some View {
        if lib.favorites.contains(url) {
            Image(systemName: "star.fill").font(.system(size: 9, weight: .bold)).foregroundStyle(.yellow)
                .padding(3).background(Circle().fill(.black.opacity(0.6))).padding(3)
        }
    }
}

/// A clip's name, or a text field while it's being renamed (Return saves, Esc cancels).
struct ClipTitle: View {
    let item: ClipItem
    let font: Font
    var text: String? = nil
    @ObservedObject private var preview = ClipPreview.shared
    @FocusState private var focused: Bool

    var body: some View {
        if preview.renaming && preview.item == item {
            TextField("Name", text: $preview.renameText)
                .textFieldStyle(.plain).font(font).lineLimit(1)
                .focused($focused)
                .onSubmit { preview.endRename(save: true) }
                .onExitCommand { preview.endRename(save: false) }
                .onAppear { focused = true }
                .padding(.horizontal, 5).padding(.vertical, 1)
                .background(RoundedRectangle(cornerRadius: 4).fill(Color.primary.opacity(0.1)))
                .overlay(RoundedRectangle(cornerRadius: 4).strokeBorder(Theme.accent.opacity(0.8)))
                .frame(minWidth: 160)
                .help("Return to save, Esc to cancel")
        } else {
            Text(text ?? item.displayName).font(font).lineLimit(1)
        }
    }
}

/// "Mostly the same as Replay 22.19.19 · Compare": opens the other clip, so the one that isn't needed can be deleted.
/// Nothing at all for clips with footage of their own.
struct TwinLink: View {
    let item: ClipItem
    @ObservedObject private var lib = ClipLibrary.shared

    var body: some View {
        if let twin = lib.twins[item.url] {
            Button { ClipPreview.shared.open(twin.other) } label: {
                Text("\(twin.label) · ") + Text("Compare").underline()
            }
            .buttonStyle(.plain).lineLimit(1).help("Shows the other clip. Delete the one you don't need.")
        }
    }
}
