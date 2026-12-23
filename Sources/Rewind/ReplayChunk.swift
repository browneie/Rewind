import Foundation
import AVFoundation
import CoreMedia

/// About ten seconds of a long replay, starting at a keyframe. It's cut from the buffer in memory and then written to
/// the drive. The file goes away with the last reference to it, so a clip being saved can still read a chunk the
/// buffer has already let go of.
final class ReplayChunk: @unchecked Sendable {
    let start: CMTime
    /// The time of the keyframe that follows. A chunk that starts exactly there carries on from this one.
    let end: CMTime
    /// When its keyframes are: a clip can start at any of them.
    let keys: [CMTime]
    let tracks: Set<AudioTrack>
    let soundName: String
    /// The game it's from ("" when everything on screen is kept).
    let game: String
    let bytes: Int64

    private let lock = NSLock()
    private var video: [EncodedFrame]
    private var audio: [AudioTrack: [CMSampleBuffer]]
    private var url: URL?
    private var index: (offset: Int64, count: Int) = (0, 0)
    private var formats: [AudioTrack?: [CMFormatDescription]] = [:]

    init(video: [EncodedFrame], audio: [AudioTrack: [CMSampleBuffer]], end: CMTime, soundName: String, game: String) {
        self.video = video
        self.audio = audio
        self.end = end
        self.soundName = soundName
        self.game = game
        start = video[0].pts
        keys = video.filter(\.isKey).map(\.pts)
        tracks = Set(audio.filter { !$0.value.isEmpty }.keys)
        bytes = Int64(video.reduce(0) { $0 + $1.size } + audio.values.joined().reduce(0) { $0 + $1.totalSampleSize })
    }

    deinit { if let url { try? FileManager.default.removeItem(at: url) } }

    var onDrive: Bool { lock.lock(); defer { lock.unlock() }; return url != nil }

    /// Writes it to `folder` and lets go of the copy in memory. Stays in memory if that fails.
    func write(to folder: URL) throws {
        lock.lock(); let video = self.video, audio = self.audio, done = url != nil; lock.unlock()
        guard !done else { return }
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let file = folder.appendingPathComponent(UUID().uuidString)
        let fd = open(file.path, O_WRONLY | O_CREAT | O_EXCL, 0o600) // everything on screen is in here: only this user can read it
        guard fd >= 0 else { throw RewindError(String(cString: strerror(errno))) }
        defer { close(fd) }
        _ = fcntl(fd, F_NOCACHE, 1) // it's rarely read back, so it shouldn't push the game's files out of memory
        do {
            var formats: [AudioTrack?: [CMFormatDescription]] = [:]
            var numbers: [Int64] = []
            var offset: Int64 = 0
            var pending = Data()
            func flush() throws {
                try pending.withUnsafeBytes { raw in
                    var at = 0
                    while at < raw.count {
                        let n = Darwin.write(fd, raw.baseAddress! + at, raw.count - at)
                        guard n > 0 else { if n < 0, errno == EINTR { continue }; throw RewindError(String(cString: strerror(errno))) }
                        at += n
                    }
                }
                pending.removeAll(keepingCapacity: true)
            }
            for (track, samples) in [(nil, video.map(\.sample))] + audio.sorted(by: { $0.key < $1.key }).map({ (Optional($0.key), $0.value) }) {
                var known: [CMFormatDescription] = []
                numbers += [Int64(samples.count), offset]
                for (i, s) in samples.enumerated() {
                    guard let format = s.formatDescription, let data = try s.dataBuffer?.dataBytes() else { throw RewindError("A frame has no picture.") }
                    if known.last != format { known.append(format) }
                    let sizes = track == nil ? [] : (try? s.sampleSizes()) ?? []
                    numbers += [s.presentationTimeStamp.value, Int64(s.presentationTimeStamp.timescale), Int64(data.count), Int64(known.count - 1),
                                track == nil ? (video[i].isKey ? 1 : 0) : Int64(s.numSamples), Int64(sizes.count)] + sizes.map(Int64.init)
                    pending.append(data)
                    offset += Int64(data.count)
                    if pending.count > 1 << 20 { try flush() }
                }
                formats[track] = known
            }
            numbers.withUnsafeBytes { pending.append(contentsOf: $0) }
            try flush()
            lock.lock()
            self.formats = formats
            index = (offset, numbers.count)
            url = file
            self.video = []
            self.audio = [:]
            lock.unlock()
        } catch {
            try? FileManager.default.removeItem(at: file)
            throw error
        }
    }

    /// The samples of one track (nil: the video), read back from the drive if that's where they are.
    func samples(_ wanted: AudioTrack?) throws -> [CMSampleBuffer] {
        lock.lock()
        let url = self.url, index = self.index, formats = self.formats
        let inMemory = wanted.map { audio[$0] ?? [] } ?? video.map(\.sample)
        lock.unlock()
        guard let url else { return inMemory }
        guard let known = formats[wanted] else { return [] }
        let file = try FileHandle(forReadingFrom: url)
        defer { try? file.close() }
        func read(_ offset: Int64, _ count: Int) throws -> Data {
            try file.seek(toOffset: UInt64(offset))
            guard let d = try file.read(upToCount: count), d.count == count else { throw RewindError("Part of the replay couldn't be read.") }
            return d
        }
        let numbers = try read(index.offset, index.count * 8).withUnsafeBytes { Array($0.bindMemory(to: Int64.self)) }
        var at = 0
        for track in [nil] + formats.keys.compactMap({ $0 }).sorted().map(Optional.some) {
            let count = Int(numbers[at]), from = numbers[at + 1]
            at += 2
            var items: [(pts: CMTime, size: Int, format: Int, value: Int, sizes: ArraySlice<Int64>)] = []
            for _ in 0..<count {
                let sizes = Int(numbers[at + 5])
                items.append((CMTime(value: numbers[at], timescale: Int32(numbers[at + 1])), Int(numbers[at + 2]), Int(numbers[at + 3]),
                              Int(numbers[at + 4]), numbers[(at + 6)..<(at + 6 + sizes)]))
                at += 6 + sizes
            }
            guard track == wanted else { continue }
            let data = try read(from, items.reduce(0) { $0 + $1.size })
            var offset = 0
            return try items.map { item in
                defer { offset += item.size }
                let block = try CMBlockBuffer(length: item.size)
                try data.withUnsafeBytes { try block.replaceDataBytes(with: UnsafeRawBufferPointer(rebasing: $0[offset..<(offset + item.size)])) }
                return try track == nil ? Self.frame(block, known[item.format], item.pts, key: item.value == 1)
                                        : Self.sound(block, known[item.format], item.pts, count: item.value, sizes: item.sizes)
            }
        }
        return []
    }

    private static func frame(_ block: CMBlockBuffer, _ format: CMFormatDescription, _ pts: CMTime, key: Bool) throws -> CMSampleBuffer {
        let s = try CMSampleBuffer(dataBuffer: block, formatDescription: format, numSamples: 1,
                                   sampleTimings: [CMSampleTimingInfo(duration: .invalid, presentationTimeStamp: pts, decodeTimeStamp: .invalid)],
                                   sampleSizes: [block.dataLength])
        if !key, let list = CMSampleBufferGetSampleAttachmentsArray(s, createIfNecessary: true) as? [NSMutableDictionary] {
            list.first?[kCMSampleAttachmentKey_NotSync] = true
            list.first?[kCMSampleAttachmentKey_DependsOnOthers] = true
        }
        return s
    }

    private static func sound(_ block: CMBlockBuffer, _ format: CMFormatDescription, _ pts: CMTime, count: Int, sizes: ArraySlice<Int64>) throws -> CMSampleBuffer {
        var offset: Int64 = 0
        let packets = sizes.map { size in
            defer { offset += size }
            return AudioStreamPacketDescription(mStartOffset: offset, mVariableFramesInPacket: 0, mDataByteSize: UInt32(size))
        }
        // Compressed sound has a size for each packet; raw sound (kept when compressing failed) has none or one.
        let aac = CMFormatDescriptionGetMediaSubType(format) == kAudioFormatMPEG4AAC
        var sample: CMSampleBuffer?
        let status = CMAudioSampleBufferCreateReadyWithPacketDescriptions(allocator: kCFAllocatorDefault, dataBuffer: block, formatDescription: format,
                                                                          sampleCount: count, presentationTimeStamp: pts,
                                                                          packetDescriptions: aac ? packets : nil, sampleBufferOut: &sample)
        guard status == noErr, let sample else { throw RewindError("Part of the replay's sound couldn't be read (\(status)).") }
        if aac { AACTrackEncoder.noteWarmUp(sample) }
        return sample
    }
}

/// Keeping replays on the drive, so they can go back for hours.
struct LongReplay: Equatable {
    /// How much room it may take; the oldest footage goes first.
    var limit: Int64
    /// Always left free on the drive.
    var reserve: Int64 = 10_000_000_000
    var folder = LongReplay.folder

    /// In Caches: Time Machine skips that, and the uninstaller clears it.
    static let folder = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0]
        .appendingPathComponent(Bundle.main.bundleIdentifier ?? "local.rewind").appendingPathComponent("Replay")

    /// Removes what a crash or a forced quit left behind. These are Rewind's own temporary files, never clips.
    static func removeLeftovers() { try? FileManager.default.removeItem(at: folder) }
}
