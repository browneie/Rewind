import Foundation
import CoreMedia

struct ReplaySnapshot {
    /// Parts that come before `video`, oldest first (long replays). The first may only be there for the sound it ends with.
    var older: [ReplayChunk] = []
    var video: [EncodedFrame]
    var audio: [AudioTrack: [CMSampleBuffer]]
    /// What the clip's own sound is called: "All sound", or the captured app's name.
    var soundName = SoundNames.all
    /// The clip's first and last frame. The first is always a keyframe.
    var start = CMTime.invalid, end = CMTime.invalid

    var isEmpty: Bool { !(start < end) }
    var seconds: Double { isEmpty ? 0 : (end - start).seconds }
}

/// Rolling buffer of already-encoded video and sound, like ShadowPlay's Instant Replay.
/// Always starts on a keyframe so a clip can be written without re-encoding.
///
/// It's all in memory, unless long replays are on (`long`): then only the newest minute is, and older footage is cut into
/// chunks that go to the drive. Only what was on screen while a game was in front (`setInGame`) may be written there; the
/// rest stays in memory and is dropped once it's older than `duration`, which leaves a gap that no clip runs across.
final class ReplayBuffer: @unchecked Sendable {
    /// A run of footage without gaps. Times are on the capture clock.
    struct Stretch: Equatable { var start: Double, end: Double, bytes: Int64, game: String, isCurrent: Bool }

    static let inMemory = 60.0, chunkLength = 10.0
    /// Chunks waiting for a slow drive, before giving up on it.
    static let mostWaiting: Int64 = 256_000_000

    private let lock = NSLock()
    private let drive = DispatchQueue(label: "rewind.replay-drive", qos: .utility)
    private var video: [EncodedFrame] = []
    private var audio: [AudioTrack: [CMSampleBuffer]] = [:]
    private var videoBytes = 0
    private var _duration: Double = 120
    private var _soundName = SoundNames.all
    private var _long: LongReplay?
    private var chunks: [ReplayChunk] = []
    /// When a game was in front; the last one is open (`to` is infinite) while one still is.
    private var inGame: [(from: Double, to: Double, name: String)] = []
    private var waiting: Int64 = 0
    /// The drive is full, too slow or gone: everything stays in memory until the next game or restart.
    private var driveFailed = false
    /// Called once when that happens, from a background queue.
    var onDriveProblem: (@Sendable (String) -> Void)?

    /// What the buffer's own sound is called (set when capture starts).
    var soundName: String {
        get { lock.lock(); defer { lock.unlock() }; return _soundName }
        set { lock.lock(); _soundName = newValue; lock.unlock() }
    }

    var duration: Double {
        get { lock.lock(); defer { lock.unlock() }; return _duration }
        set { lock.lock(); _duration = newValue; trimLocked(); lock.unlock() }
    }

    /// nil: replays stay in memory.
    var long: LongReplay? {
        get { lock.lock(); defer { lock.unlock() }; return _long }
        set {
            lock.lock()
            let gone = newValue == nil ? chunks : []
            if newValue == nil { chunks = [] }
            if newValue != _long { driveFailed = false }
            _long = newValue
            lock.unlock()
            release(gone)
        }
    }

    /// Which game is in front, so what's on screen may go to the drive: nil for none, "" for anything at all. The last 3 seconds before it stops don't count: by the time
    /// Rewind hears that another app came forward, it has already been on screen for a moment.
    func setInGame(_ game: String?, at t: Double) {
        lock.lock(); defer { lock.unlock() }
        let open = inGame.last?.to == .infinity ? inGame.last : nil
        guard open?.name != game else { return }
        if let open {
            inGame[inGame.count - 1].to = t - 3
            if t - 3 <= open.from { inGame.removeLast() }
        }
        if let game { inGame.append((t, .infinity, game)); driveFailed = false }
    }

    func append(_ frame: EncodedFrame) {
        lock.lock(); defer { lock.unlock() }
        if video.isEmpty && !frame.isKey { return }
        video.append(frame)
        videoBytes += frame.size
        trimLocked()
    }

    func appendAudio(_ sample: CMSampleBuffer, track: AudioTrack) {
        lock.lock(); defer { lock.unlock() }
        audio[track, default: []].append(sample)
        // Bound audio even while the screen is static and no video frames arrive.
        let newest = sample.presentationTimeStamp.seconds
        trimAudioLocked(track, before: newest - (_long == nil ? _duration : max(_duration, Self.inMemory + Self.chunkLength)) - 2)
    }

    private func trimLocked() {
        guard let newest = video.last?.pts.seconds else { return }
        while let first = video.first?.pts.seconds {
            let games = _long == nil || driveFailed ? [] : inGame
            if let game = games.first(where: { $0.from <= first && first < $0.to }) {
                let keep = min(Self.inMemory, _duration)
                guard newest - first >= keep + Self.chunkLength else { break }
                if let cut = nextCutLocked(before: min(newest - keep, game.to)) { chunkLocked(cut, end: video[cut].pts, game: game.name); continue }
                if game.to > newest - keep { break } // a keyframe is still to come
            }
            // Keep from the last keyframe at or before the cutoff, so the clip is at least `duration` long, and
            // everything from the next game on.
            let cutoff = newest - _duration, next = games.first { $0.from > first }?.from ?? .infinity
            var cut = 0
            var i = 0
            while i < video.count, video[i].pts.seconds <= cutoff {
                if video[i].isKey {
                    cut = i
                    if i > 0, video[i].pts.seconds >= next { break }
                }
                i += 1
            }
            if cut == 0 { break }
            dropLocked(cut)
        }
        guard let first = video.first?.pts.seconds else { return }
        for t in audio.keys { trimAudioLocked(t, before: first - 0.5) }
        while let game = inGame.first, game.to < first { inGame.removeFirst() }
        // Chunks the drive didn't take only count as far back as a replay in memory goes.
        if driveFailed { chunks.removeAll { $0.end.seconds < newest - _duration && !$0.onDrive } }
    }

    /// Where to end the next chunk: at the last keyframe that makes it `chunkLength` or shorter, or else the first there is.
    private func nextCutLocked(before limit: Double) -> Int? {
        let long = video[0].pts.seconds + Self.chunkLength
        var cut: Int?
        for i in 1..<max(video.count, 1) {
            let t = video[i].pts.seconds
            if t > limit || t > long && cut != nil { break }
            if video[i].isKey { cut = i }
        }
        return cut
    }

    private func dropLocked(_ count: Int) {
        for f in video[..<count] { videoBytes -= f.size }
        video.removeFirst(count)
    }

    /// Cuts the first `count` frames and their sound off as a chunk, and hands it to the drive.
    private func chunkLocked(_ count: Int, end: CMTime, game: String) {
        guard let long = _long else { return }
        var sound: [AudioTrack: [CMSampleBuffer]] = [:]
        for track in Array(audio.keys) {
            let n = audio[track]!.firstIndex { $0.presentationTimeStamp >= end } ?? audio[track]!.count
            sound[track] = Array(audio[track]!.prefix(n))
            audio[track]!.removeFirst(n)
        }
        let chunk = ReplayChunk(video: Array(video[..<count]), audio: sound, end: end, soundName: _soundName, game: game)
        dropLocked(count)
        chunks.append(chunk)
        waiting += chunk.bytes
        if waiting > Self.mostWaiting { failLocked("The drive is too slow") }
        drive.async { [self] in
            lock.lock(); let skip = driveFailed || _long == nil; lock.unlock()
            var problem: String?
            if !skip { do { try chunk.write(to: long.folder) } catch { problem = error.localizedDescription } }
            let free = LiveRecorder.freeSpace(long.folder.appendingPathComponent("x")) ?? .max
            lock.lock()
            waiting -= chunk.bytes
            var gone: [ReplayChunk] = []
            var total = chunks.reduce(0) { $0 + $1.bytes }, freed: Int64 = 0
            while chunks.count > 1, total > long.limit || free < long.reserve - freed {
                let old = chunks.removeFirst()
                total -= old.bytes
                freed += old.bytes
                gone.append(old)
            }
            if !skip, problem == nil, free < long.reserve - freed { problem = "The drive is almost full" }
            if let problem { failLocked(problem) }
            lock.unlock()
            gone = [] // their files go here, not while the lock is held
        }
    }

    private func failLocked(_ why: String) {
        guard !driveFailed else { return }
        driveFailed = true
        let report = onDriveProblem
        drive.async { report?(why) }
    }

    /// Lets go of chunks away from the lock and the main thread, as that removes their files.
    private func release(_ gone: [ReplayChunk]) {
        guard !gone.isEmpty else { return }
        drive.async { withExtendedLifetime(gone) {} }
    }

    private func trimAudioLocked(_ track: AudioTrack, before time: Double) {
        // A second's worth at a time: this runs for every frame and packet. In place, since a copy of a long replay's list is slow.
        guard let oldest = audio[track]?.first, oldest.presentationTimeStamp.seconds < time - 1,
              let idx = audio[track]?.firstIndex(where: { $0.presentationTimeStamp.seconds >= time }) else { return }
        audio[track]?.removeFirst(idx)
    }

    // MARK: Saving

    /// The chunks that lead up to `time` without a gap, oldest first.
    private func runLocked(upTo time: CMTime, in list: ArraySlice<ReplayChunk>) -> ArraySlice<ReplayChunk> {
        var from = list.endIndex, time = time
        while from > list.startIndex, list[from - 1].end == time { from -= 1; time = list[from].start }
        return list[from...]
    }

    /// The last `seconds`, or as much of them as there is without a gap. nil: the replay length.
    func snapshot(seconds: Double? = nil) -> ReplaySnapshot {
        lock.lock(); defer { lock.unlock() }
        guard let first = video.first, let last = video.last else { return ReplaySnapshot(video: [], audio: [:], soundName: _soundName) }
        let cutoff = last.pts.seconds - (seconds ?? _duration)
        let run = runLocked(upTo: first.pts, in: chunks[...])
        var snap = ReplaySnapshot(video: video, audio: audio, soundName: _soundName, start: first.pts, end: last.pts)
        // The chunk it starts in, and the one before that: AAC needs the sound from just before the clip.
        let i = run.lastIndex { $0.start.seconds <= cutoff }
        if first.pts.seconds <= cutoff {
            snap.start = video.last { $0.isKey && $0.pts.seconds <= cutoff }?.pts ?? first.pts
            snap.older = Array(run.suffix(1))
        } else if let from = i ?? (run.isEmpty ? nil : run.startIndex) {
            snap.start = run[from].keys.last { $0.seconds <= cutoff } ?? run[from].start
            snap.older = Array(run[max(from - 1, run.startIndex)...])
        }
        return snap
    }

    /// One of `stretches`, whole.
    func snapshot(of stretch: Stretch) -> ReplaySnapshot {
        if stretch.isCurrent { return snapshot(seconds: .infinity) }
        lock.lock(); defer { lock.unlock() }
        let part = chunks.filter { $0.start.seconds >= stretch.start && $0.end.seconds <= stretch.end }
        guard let first = part.first, let last = part.last else { return ReplaySnapshot(video: [], audio: [:]) }
        return ReplaySnapshot(older: part, video: [], audio: [:], soundName: first.soundName, start: first.start, end: last.end)
    }

    /// The footage there is, newest first, split where it has gaps.
    func stretches() -> [Stretch] {
        lock.lock(); defer { lock.unlock() }
        var out: [Stretch] = []
        var rest = chunks[...]
        if let a = video.first, let b = video.last {
            let run = runLocked(upTo: a.pts, in: rest)
            out.append(Stretch(start: (run.first?.start ?? a.pts).seconds, end: b.pts.seconds,
                               bytes: run.reduce(Int64(videoBytes)) { $0 + $1.bytes }, game: "", isCurrent: true))
            rest = rest[..<run.startIndex]
        }
        while let last = rest.last {
            let run = runLocked(upTo: last.end, in: rest)
            out.append(Stretch(start: run.first!.start.seconds, end: last.end.seconds, bytes: run.reduce(0) { $0 + $1.bytes }, game: last.game, isCurrent: false))
            rest = rest[..<run.startIndex]
        }
        return out
    }

    // MARK: Emptying

    /// Forgets everything, chunks on the drive too.
    func clear() {
        lock.lock()
        let gone = chunks
        chunks = []
        dropAllLocked()
        lock.unlock()
        release(gone)
    }

    /// Capture is restarting, and new frames can't follow the old ones in one clip. Long replays keep what they have.
    func interrupt() {
        lock.lock(); defer { lock.unlock() }
        while _long != nil, !driveFailed, let first = video.first?.pts.seconds {
            if let game = inGame.first(where: { $0.from <= first && first < $0.to }) {
                if let cut = nextCutLocked(before: game.to) { chunkLocked(cut, end: video[cut].pts, game: game.name); continue }
                let count = video.firstIndex { $0.pts.seconds > game.to } ?? video.count
                chunkLocked(count, end: video[count - 1].pts, game: game.name)
            } else if let game = inGame.first(where: { $0.from > first }), let i = video.firstIndex(where: { $0.isKey && $0.pts.seconds >= game.from }) {
                dropLocked(i)
            } else { break }
            if let key = video.firstIndex(where: \.isKey) { dropLocked(key) } else { break }
        }
        dropAllLocked()
    }

    private func dropAllLocked() {
        video.removeAll(); audio.removeAll(); videoBytes = 0
    }

    /// Waits for what's been handed to the drive (self-test).
    func waitForDrive() { drive.sync {} }

    var bufferedSeconds: Double {
        lock.lock(); defer { lock.unlock() }
        guard let first = video.first, let b = video.last?.pts.seconds else { return 0 }
        return min(b - (runLocked(upTo: first.pts, in: chunks[...]).first?.start ?? first.pts).seconds, _duration)
    }

    /// Bytes held in memory.
    var bytes: Int {
        lock.lock(); defer { lock.unlock() }
        return videoBytes
    }
}

/// Fans encoded video and audio out to the replay buffer and the active recording, from capture threads.
final class MediaRouter: @unchecked Sendable {
    let replay = ReplayBuffer()
    private let lock = NSLock()
    private var _bufferReplay = false
    private var _recorder: LiveRecorder?
    private var _audioFormats: [AudioTrack: CMFormatDescription] = [:]

    /// Last-seen audio format per track, so a new recording can set up its audio inputs immediately.
    var audioFormats: [AudioTrack: CMFormatDescription] {
        lock.lock(); defer { lock.unlock() }; return _audioFormats
    }

    var bufferReplay: Bool {
        get { lock.lock(); defer { lock.unlock() }; return _bufferReplay }
        set { lock.lock(); _bufferReplay = newValue; lock.unlock() }
    }

    var recorder: LiveRecorder? {
        get { lock.lock(); defer { lock.unlock() }; return _recorder }
        set { lock.lock(); _recorder = newValue; lock.unlock() }
    }

    func resetAudioFormats() {
        lock.lock(); _audioFormats.removeAll(); lock.unlock()
    }

    func video(_ sample: CMSampleBuffer) {
        let frame = EncodedFrame(sample)
        lock.lock(); let rep = _bufferReplay; let rec = _recorder; lock.unlock()
        if rep { replay.append(frame) }
        rec?.appendVideo(frame)
    }

    func audio(_ sample: CMSampleBuffer, _ track: AudioTrack) {
        lock.lock()
        if _audioFormats[track] == nil, let f = sample.formatDescription { _audioFormats[track] = f }
        let rep = _bufferReplay; let rec = _recorder
        lock.unlock()
        if rep { replay.appendAudio(sample, track: track) }
        rec?.appendAudio(sample, track: track)
    }
}
