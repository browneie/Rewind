import Foundation
import AVFoundation
import CoreMedia

/// Writes a replay-buffer snapshot to an MP4. Video is passed through untouched (no re-encode);
/// audio is encoded to AAC.
enum ClipWriter {
    static func write(_ snap: ReplaySnapshot, to url: URL,
                      completion: @escaping @Sendable (Result<Double, Error>) -> Void) {
        // Written under a hidden name and renamed when done, so a half-written file never shows up as a clip.
        let tmp = url.deletingLastPathComponent().appendingPathComponent(".saving-\(UUID().uuidString).mp4")
        DispatchQueue.global(qos: .userInitiated).async {
            do {
                guard !snap.isEmpty else { throw RewindError("Nothing buffered yet.") }
                let start = snap.start, end = snap.end
                let picture = SampleFeed(snap, track: nil, from: start)
                guard let videoFormat = try picture.first()?.formatDescription else { throw RewindError("Nothing buffered yet.") }

                let writer = try AVAssetWriter(outputURL: tmp, fileType: .mp4)
                // Moving the index to the front means writing the whole file again, which takes too long for a long replay.
                writer.shouldOptimizeForNetworkUse = snap.older.count < 60
                let vin = AVAssetWriterInput(mediaType: .video, outputSettings: nil, sourceFormatHint: videoFormat)
                vin.expectsMediaDataInRealTime = false
                guard writer.canAdd(vin) else { throw RewindError("Can't write this video format to MP4.") }
                writer.add(vin)

                var jobs = [(vin, picture)]
                var audioInputs: [AVAssetWriterInput] = []
                // The clip's own sound first, then the microphone, then each app's (see SoundNames).
                for track in snap.older.reduce(into: Set(snap.audio.keys), { $0.formUnion($1.tracks) }).sorted() {
                    let sound = SampleFeed(snap, track: track, from: start)
                    guard let first = try sound.first(), let fmt = first.formatDescription else { continue }
                    let ain = audioInput(fmt, aac: first.isAAC, name: track.name(main: snap.soundName))
                    if writer.canAdd(ain) { writer.add(ain); jobs.append((ain, sound)); audioInputs.append(ain) }
                }
                SoundTracks.group(audioInputs, in: writer)

                guard writer.startWriting() else { throw writer.error ?? RewindError("Couldn't start writing.") }
                writer.startSession(atSourceTime: start)

                let group = DispatchGroup()
                for (i, job) in jobs.enumerated() {
                    let (input, feed) = job
                    group.enter()
                    var done = false
                    input.requestMediaDataWhenReady(on: DispatchQueue(label: "rewind.clip.\(i)")) {
                        guard !done else { return }
                        while input.isReadyForMoreMediaData {
                            guard let sample = feed.next(), writer.status == .writing, input.append(sample) else {
                                done = true
                                input.markAsFinished()
                                group.leave()
                                return
                            }
                        }
                    }
                }
                let feeds = jobs.map(\.1)
                group.notify(queue: .global()) {
                    if let error = feeds.lazy.compactMap(\.error).first {
                        writer.cancelWriting()
                        try? FileManager.default.removeItem(at: tmp)
                        completion(.failure(error))
                        return
                    }
                    writer.finishWriting {
                        do {
                            guard writer.status == .completed else { throw writer.error ?? RewindError("Writing the clip failed.") }
                            try FileManager.default.moveItem(at: tmp, to: url)
                            completion(.success((end - start).seconds))
                        } catch {
                            try? FileManager.default.removeItem(at: tmp)
                            completion(.failure(error))
                        }
                    }
                }
            } catch {
                try? FileManager.default.removeItem(at: tmp)
                completion(.failure(error))
            }
        }
    }
}

/// Hands out one track of a snapshot, from `start` to its end, reading a chunk at a time from the drive.
/// Used from one queue at a time.
private final class SampleFeed: @unchecked Sendable {
    private let track: AudioTrack?
    private let start: CMTime, end: CMTime
    private var chunks: ArraySlice<ReplayChunk>
    private var rest: [CMSampleBuffer]
    private var loaded: ArraySlice<CMSampleBuffer> = []
    private var timeline = SoundTimeline()
    private(set) var error: Error?

    init(_ snap: ReplaySnapshot, track: AudioTrack?, from start: CMTime) {
        self.track = track
        self.start = start
        end = snap.end
        chunks = snap.older[...]
        rest = track.map { snap.audio[$0] ?? [] } ?? snap.video.map(\.sample)
    }

    /// The next sample, without taking it.
    func first() throws -> CMSampleBuffer? {
        while loaded.isEmpty {
            var next: [CMSampleBuffer]
            if let chunk = chunks.popFirst() {
                if let track, !chunk.tracks.contains(track) { continue }
                next = try chunk.samples(track)
            } else if !rest.isEmpty {
                next = rest
                rest = []
            } else { return nil }
            // AAC needs the packets just before the clip to warm up on.
            let from = track != nil && next.first?.isAAC == true ? start - CMTime(value: 4096, timescale: 48_000) : start
            next.removeAll { $0.presentationTimeStamp < from || $0.presentationTimeStamp > end }
            loaded = next[...]
        }
        return loaded.first
    }

    /// nil at the end, or when a chunk can't be read (see `error`).
    func next() -> CMSampleBuffer? {
        do {
            while let sample = try first() {
                loaded.removeFirst()
                if track == nil { return sample }
                if let placed = timeline.place(sample) { return placed }
            }
            return nil
        } catch { self.error = error; return nil }
    }
}

/// An audio input for a sound track: raw sound is encoded to AAC, app tracks (already AAC) are copied.
private func audioInput(_ format: CMFormatDescription, aac: Bool, name: String, realTime: Bool = false) -> AVAssetWriterInput {
    let input = aac ? AVAssetWriterInput(mediaType: .audio, outputSettings: nil, sourceFormatHint: format)
                    : AVAssetWriterInput(mediaType: .audio, outputSettings: aacSettings(for: format))
    input.expectsMediaDataInRealTime = realTime
    input.metadata = SoundTracks.metadata(name: name)
    return input
}

/// A manual recording that's written to disk as it happens (video passed through, audio → AAC).
/// It gets a track for each app that had one when it started; apps heard later are only in the clip's own sound
/// (a file's tracks are fixed once writing starts).
/// The file's index is written every 2 seconds, so a crash, a power cut or a full drive costs seconds, not the recording.
final class LiveRecorder: @unchecked Sendable {
    let url: URL
    private let lock = NSLock()
    private let wantedTracks: Set<AudioTrack>
    private let soundName: String
    private var formats: [AudioTrack: CMFormatDescription]
    private var firstFrameTime: Double?
    /// Asks the encoder for a keyframe so the file can start right away.
    var requestKeyframe: (() -> Void)?
    /// Called once, from a capture thread, when the recording has to stop: the drive is nearly full or can't be written.
    var onProblem: (@Sendable (String) -> Void)?
    /// Recording stops with this much room left, enough to finish the file.
    static let reserve: Int64 = 500_000_000
    private let reserve: Int64
    private var reported = false
    private var lastSpaceCheck = 0.0
    private var needsKeyframe = false
    private var _dropped = 0
    /// Frames left out because the drive couldn't keep up.
    var dropped: Int { lock.lock(); defer { lock.unlock() }; return _dropped }
    private var writer: AVAssetWriter?
    private var videoInput: AVAssetWriterInput?
    private var audioInputs: [AudioTrack: AVAssetWriterInput] = [:]
    private var timelines: [AudioTrack: SoundTimeline] = [:]
    private var startPTS: CMTime = .invalid
    private var lastPTS: CMTime = .invalid
    private var finished = false
    private var failure: Error?
    /// The first and last frame's times on the capture clock.
    var span: (start: Double, end: Double)? {
        lock.lock(); defer { lock.unlock() }
        return startPTS.isValid && lastPTS.isValid ? (startPTS.seconds, lastPTS.seconds) : nil
    }

    init(url: URL, tracks: Set<AudioTrack>, knownFormats: [AudioTrack: CMFormatDescription] = [:], soundName: String = SoundNames.all,
         reserve: Int64 = LiveRecorder.reserve) {
        self.url = url
        self.reserve = reserve
        self.wantedTracks = tracks
        self.soundName = soundName
        self.formats = knownFormats.filter { tracks.contains($0.key) }
    }

    func appendVideo(_ frame: EncodedFrame) {
        lock.lock(); defer { lock.unlock() }
        guard !finished else { return }
        if writer == nil {
            let now = CACurrentMediaTime()
            if firstFrameTime == nil { firstFrameTime = now }
            guard frame.isKey, let fmt = frame.sample.formatDescription else { return }
            // Wait (briefly) until we've seen each audio track's format so it can get its own input.
            let haveAll = wantedTracks.allSatisfy { formats[$0] != nil }
            guard haveAll || now - firstFrameTime! > 1.0 else { return }
            do { try makeWriter(videoFormat: fmt, start: frame.pts) } catch {
                failure = error; finished = true; problem(error.localizedDescription); return
            }
        }
        guard let vin = videoInput, let writer else { return }
        let now = CACurrentMediaTime()
        if now - lastSpaceCheck > 2 {
            lastSpaceCheck = now
            if let free = Self.freeSpace(url), free < reserve { problem("The drive is almost full") }
        }
        guard writer.status == .writing else {
            failure = failure ?? writer.error
            problem(writer.error?.localizedDescription ?? "The recording can't be written")
            return
        }
        // The frames after a missing one build on it, so skip ahead to the next keyframe instead of saving a broken picture.
        if !vin.isReadyForMoreMediaData || needsKeyframe && !frame.isKey {
            _dropped += 1
            if !needsKeyframe { needsKeyframe = true; requestKeyframe?() }
            return
        }
        needsKeyframe = false
        if vin.append(frame.sample) { lastPTS = frame.pts } else { failure = writer.error }
    }

    /// Call with the lock held.
    private func problem(_ message: String) {
        guard !reported else { return }
        reported = true
        onProblem?(message)
    }

    /// Room left on the drive `url` is on; nil when it doesn't say (some network drives report 0).
    static func freeSpace(_ url: URL) -> Int64? {
        var s = statfs()
        guard statfs(url.deletingLastPathComponent().path, &s) == 0, s.f_bavail > 0 else { return nil }
        return Int64(s.f_bavail) * Int64(s.f_bsize)
    }

    func appendAudio(_ sample: CMSampleBuffer, track: AudioTrack) {
        lock.lock(); defer { lock.unlock() }
        guard !finished else { return }
        guard writer != nil else {
            if formats[track] == nil, let f = sample.formatDescription {
                formats[track] = f
                if wantedTracks.allSatisfy({ formats[$0] != nil }) { requestKeyframe?() }
            }
            return
        }
        guard let ain = audioInputs[track], sample.presentationTimeStamp >= startPTS,
              ain.isReadyForMoreMediaData else { return }
        // shortcut: AAC's warm-up costs the recording's first 0.05 s of sound; keep the last few packets if that ever matters.
        guard let placed = timelines[track, default: SoundTimeline()].place(sample) else { return }
        ain.append(placed)
    }

    private func makeWriter(videoFormat: CMFormatDescription, start: CMTime) throws {
        let w = try AVAssetWriter(outputURL: url, fileType: .mp4)
        w.movieFragmentInterval = CMTime(value: 2, timescale: 1)
        let vin = AVAssetWriterInput(mediaType: .video, outputSettings: nil, sourceFormatHint: videoFormat)
        vin.expectsMediaDataInRealTime = true
        guard w.canAdd(vin) else { throw RewindError("Can't write this video format to MP4.") }
        w.add(vin)
        var inputs: [AVAssetWriterInput] = []
        for t in wantedTracks.sorted() {
            guard let fmt = formats[t] else { continue }
            let ain = audioInput(fmt, aac: CMFormatDescriptionGetMediaSubType(fmt) == kAudioFormatMPEG4AAC,
                                 name: t.name(main: soundName), realTime: true)
            if w.canAdd(ain) { w.add(ain); audioInputs[t] = ain; inputs.append(ain) }
        }
        SoundTracks.group(inputs, in: w)
        guard w.startWriting() else { throw w.error ?? RewindError("Couldn't start writing.") }
        w.startSession(atSourceTime: start)
        writer = w
        videoInput = vin
        startPTS = start
    }

    /// Finishes the file. Calls back with the recording's length.
    func finish(_ completion: @escaping @Sendable (Result<Double, Error>) -> Void) {
        lock.lock()
        finished = true
        guard let w = writer, w.status == .writing else {
            let err = failure ?? writer?.error ?? RewindError("No video was captured.")
            lock.unlock()
            salvage(err, completion)
            return
        }
        videoInput?.markAsFinished()
        audioInputs.values.forEach { $0.markAsFinished() }
        let length = lastPTS.isValid ? (lastPTS - startPTS).seconds : 0
        lock.unlock()
        w.finishWriting {
            if w.status == .completed { completion(.success(length)) }
            else { self.salvage(w.error ?? RewindError("Writing the recording failed."), completion) }
        }
    }

    /// The file couldn't be finished: keeps what was written up to the last index, if it plays.
    private func salvage(_ error: Error, _ completion: @escaping @Sendable (Result<Double, Error>) -> Void) {
        let url = self.url, recorded = span.map { $0.end - $0.start } ?? 0
        Task {
            let length = (try? await AVURLAsset(url: url).load(.duration).seconds) ?? 0
            if length > 0 { completion(.success(length)); return }
            if recorded < 4 { try? FileManager.default.removeItem(at: url) } // too short to have an index yet: nothing in it plays
            completion(.failure(error))
        }
    }
}
