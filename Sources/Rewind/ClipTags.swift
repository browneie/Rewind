import Foundation
import Darwin

/// Rewind's notes on a clip, kept in the file's extended attributes so they stay with it when it's renamed,
/// moved within the Mac or converted: which game it's from, and (for renamed clips) what kind of clip it is.
enum ClipTags {
    enum Key: String {
        /// The game (app) the clip was saved from: "Roblox", "Minecraft".
        case game = "local.rewind.game"
        /// "replay", "recording", "screenshot" or "app": set when a clip is renamed, so Rewind still knows it.
        case kind = "local.rewind.kind"
        /// Set once Free up space has shrunk a clip (or found it couldn't be made much smaller).
        case shrunk = "local.rewind.shrunk"
        /// "1" on favourites: kept by auto-cleanup and Free up space.
        case favorite = "local.rewind.favorite"
        /// The keys and clicks pressed during the clip (see InputLog).
        case inputs = "local.rewind.inputs"
        /// When its footage starts and ends (see ClipSpan).
        case span = "local.rewind.span"
        /// The parts that were also saved as replays, highlighted in the player (see ClipMarks).
        case marks = "local.rewind.marks"
        /// Which folder it's backed up in (see Backup), so a renamed clip isn't copied twice.
        case backup = "local.rewind.backup"
    }

    static func get(_ url: URL, _ key: Key) -> String? {
        url.withUnsafeFileSystemRepresentation { path -> String? in
            guard let path else { return nil }
            let size = getxattr(path, key.rawValue, nil, 0, 0, 0)
            guard size > 0 else { return nil }
            var data = [UInt8](repeating: 0, count: size)
            guard getxattr(path, key.rawValue, &data, size, 0, 0) == size else { return nil }
            return String(bytes: data, encoding: .utf8)
        }
    }

    static func set(_ url: URL, _ key: Key, _ value: String?) {
        url.withUnsafeFileSystemRepresentation { path in
            guard let path else { return }
            if let value, !value.isEmpty {
                let bytes = Array(value.utf8)
                setxattr(path, key.rawValue, bytes, bytes.count, 0, 0)
            } else {
                removexattr(path, key.rawValue, 0)
            }
        }
    }

    /// A trimmed or converted copy of `range` (seconds) keeps its source's game and times, and the keys pressed in it
    /// if they weren't drawn on it. `replaces`: it takes its source's place (Free up space).
    static func copy(from source: URL, to dest: URL, range: ClosedRange<Double>, inputs: Bool = true, replaces: Bool = false) {
        set(dest, .game, get(source, .game))
        set(dest, .span, replaces ? get(source, .span) : get(source, .span).flatMap(ClipSpan.init)?.part(from: range.lowerBound, to: range.upperBound).text)
        set(dest, .marks, get(source, .marks).flatMap(ClipMarks.init)?.part(from: range.lowerBound, to: range.upperBound)?.text)
        if inputs { set(dest, .inputs, get(source, .inputs).flatMap(InputTrack.init)?.part(from: range.lowerBound, to: range.upperBound)?.text) }
    }
}

/// When a clip's footage starts and ends, in milliseconds since 1970, and whether it was made from another clip (a trim
/// or conversion). Kept in the clip's `span` note as "start-end", with "-copy" after it for those.
/// (The Windows app's ClipTags.cs has the same rules.)
struct ClipSpan: Equatable {
    var start: Int64, end: Int64, isCopy = false

    init(start: Int64, end: Int64, isCopy: Bool = false) { (self.start, self.end, self.isCopy) = (start, end, isCopy) }

    init?(_ text: String) {
        let p = text.split(separator: "-", omittingEmptySubsequences: false)
        guard p.count == 2 || p.count == 3 && p[2] == "copy", let s = Int64(p[0]), let e = Int64(p[1]), s >= 0, e > s else { return nil }
        self.init(start: s, end: e, isCopy: p.count == 3)
    }

    var text: String { "\(start)-\(end)" + (isCopy ? "-copy" : "") }

    func part(from: Double, to: Double) -> ClipSpan {
        ClipSpan(start: start + Int64(from * 1000), end: min(end, start + Int64(to * 1000)), isCopy: true)
    }

    /// How much footage two clips share, in milliseconds.
    func shared(_ other: ClipSpan) -> Int64 { max(0, min(end, other.end) - max(start, other.start)) }

    /// They share at least half of the longer one: likely the same moment saved twice. Never for a clip made from another,
    /// or for a short clip inside a much longer one.
    func isMostlySame(as other: ClipSpan) -> Bool {
        !isCopy && !other.isCopy && shared(other) * 2 >= max(end - start, other.end - other.start)
    }

    /// This one was made from (part of) `other`: its times are inside it, give or take a second for keyframes.
    func isMade(from other: ClipSpan) -> Bool { isCopy && !other.isCopy && start >= other.start - 1000 && end <= other.end + 1000 }
}

/// The highlighted parts of a clip, in milliseconds from its start. Kept in its `marks` note as "start-end,start-end".
/// (The Windows app's ClipTags.cs has the same rules.)
struct ClipMarks: Equatable {
    var parts: [Range<Int64>]

    init(_ parts: [Range<Int64>]) { self.parts = parts }

    init?(_ text: String) {
        parts = text.split(separator: ",").compactMap { part in
            let p = part.split(separator: "-", omittingEmptySubsequences: false)
            guard p.count == 2, let s = Int64(p[0]), let e = Int64(p[1]), s >= 0, e > s else { return nil }
            return s..<e
        }
        if parts.isEmpty { return nil }
    }

    var text: String { parts.map { "\($0.lowerBound)-\($0.upperBound)" }.joined(separator: ",") }

    /// What's left of them in a clip cut from `from` to `to` (seconds). nil: none.
    func part(from: Double, to: Double) -> ClipMarks? {
        let from = Int64(from * 1000), to = Int64(to * 1000)
        let left = parts.compactMap { p -> Range<Int64>? in
            let s = max(p.lowerBound, from), e = min(p.upperBound, to)
            return s < e ? (s - from)..<(e - from) : nil
        }
        return left.isEmpty ? nil : ClipMarks(left)
    }

    /// Where a click at `t` goes: to the start of a highlight when it's within `reach`, as they're thin in a long clip.
    func snap(_ t: Double, within reach: Double) -> Double {
        parts.map { Double($0.lowerBound) / 1000 }.filter { abs($0 - t) <= reach }.min { abs($0 - t) < abs($1 - t) } ?? t
    }
}

/// Another clip with the same footage: which one, and what to say about it.
struct ClipTwin: Equatable {
    let other: ClipItem
    let label: String

    static func of(_ item: ClipItem, _ span: ClipSpan, among all: [(ClipItem, ClipSpan)]) -> ClipTwin? {
        if let (source, _) = all.first(where: { span.isMade(from: $0.1) }) { return ClipTwin(other: source, label: "Made from \(source.displayName)") }
        let same = all.filter { $0.0 != item && span.isMostlySame(as: $0.1) }
        return same.max { span.shared($0.1) < span.shared($1.1) }.map { ClipTwin(other: $0.0, label: "Mostly the same as \($0.0.displayName)") }
    }
}
