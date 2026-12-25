import Foundation
import AppKit
import AVFoundation
import CoreAudio
import CoreMedia
import Darwin

/// Watches which apps are making sound and records each one on a track of its own, through Core Audio
/// process taps, up to eight. Helper processes count as their app ("Discord Helper" is Discord), and apps
/// without a bundle (Minecraft's java) are named after their window. The captured app is skipped: its sound
/// is already the clip's own.
final class AppAudioWatcher: @unchecked Sendable {
    static let most = 8

    private let onSample: @Sendable (CMSampleBuffer, AudioTrack) -> Void
    private let onProblem: @Sendable (String) -> Void
    private let skip: Set<String>
    private let selfKey = AppIdentity.key(for: getpid())
    private let queue = DispatchQueue(label: "rewind.app-audio")
    private var timer: DispatchSourceTimer?
    private let lock = NSLock()
    private var live: [String: AppTap] = [:]
    private var failed: Set<String> = []
    private var stopped = false
    private var reported = false

    /// `skipping`: the captured app's processes. `onSample` is called with AAC sound, on a background queue.
    init(skipping pids: [pid_t], onSample: @escaping @Sendable (CMSampleBuffer, AudioTrack) -> Void,
         onProblem: @escaping @Sendable (String) -> Void) {
        skip = Set(pids.compactMap { AppIdentity.key(for: $0) })
        self.onSample = onSample
        self.onProblem = onProblem
        let t = DispatchSource.makeTimerSource(queue: queue)
        t.schedule(deadline: .now() + 0.3, repeating: 1.5)
        t.setEventHandler { [weak self] in self?.poll() }
        t.resume()
        timer = t
    }

    /// The apps being recorded right now.
    var tracks: [AudioTrack] {
        lock.lock(); defer { lock.unlock() }
        return live.values.map(\.track).sorted()
    }

    func stop() {
        queue.sync {
            stopped = true
            timer?.cancel()
            timer = nil
            lock.lock()
            let taps = Array(live.values)
            live.removeAll()
            lock.unlock()
            taps.forEach { $0.stop() }
        }
    }

    private func poll() {
        guard !stopped else { return }
        var apps: [String: [AudioProcesses.Process]] = [:]
        for p in AudioProcesses.all() {
            guard let key = AppIdentity.key(for: p.pid) else { continue }
            apps[key, default: []].append(p)
        }
        lock.lock()
        let gone = live.filter { apps[$0.key] == nil }
        for key in gone.keys { live[key] = nil }
        let current = live
        lock.unlock()
        gone.values.forEach { $0.stop() }

        for (key, procs) in apps where procs.contains(where: \.audible) {
            if key == selfKey || skip.contains(key) || failed.contains(key) { continue }
            let objects = Set(procs.map(\.object))
            if let tap = current[key] {
                // A new helper process started making sound: tap it too. Or the sound now comes at another rate.
                guard !objects.isSubset(of: tap.objects) || !tap.isCurrent else { continue }
                tap.stop()
                start(key, objects: objects, track: tap.track)
                continue
            }
            guard current.count < Self.most else { break }
            start(key, objects: objects, track: .app(uniqueName(AppIdentity.name(key: key, pid: procs[0].pid))))
        }
    }

    private func start(_ key: String, objects: Set<AudioObjectID>, track: AudioTrack) {
        do {
            let tap = try AppTap(objects: objects, track: track, onSample: onSample)
            lock.lock(); live[key] = tap; lock.unlock()
            Log.info("app sound: recording \(track.name(main: "")) on its own track")
        } catch {
            failed.insert(key)
            lock.lock(); live[key] = nil; lock.unlock()
            Log.error("app sound: can't record \(track.name(main: "")) on its own", error)
            if !reported {
                reported = true
                onProblem(error.localizedDescription)
            }
        }
    }

    /// Names are unique in a clip, and never clash with the clip's own sound or the microphone's.
    private func uniqueName(_ name: String) -> String {
        lock.lock(); defer { lock.unlock() }
        let taken = Set(live.values.map { $0.track.name(main: "") } + [SoundNames.all, SoundNames.mic])
        var candidate = name.isEmpty ? "App" : name
        var n = 2
        while taken.contains(candidate) { candidate = "\(name) \(n)"; n += 1 }
        return candidate
    }
}

/// The processes Core Audio knows, and whether each is playing sound right now (macOS 14.2+).
enum AudioProcesses {
    struct Process { let object: AudioObjectID; let pid: pid_t; let audible: Bool }

    static func all() -> [Process] {
        let system = AudioObjectID(kAudioObjectSystemObject)
        var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyProcessObjectList,
                                              mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(system, &addr, 0, nil, &size) == noErr, size > 0 else { return [] }
        var ids = [AudioObjectID](repeating: 0, count: Int(size) / MemoryLayout<AudioObjectID>.size)
        guard AudioObjectGetPropertyData(system, &addr, 0, nil, &size, &ids) == noErr else { return [] }
        return ids.compactMap { id in
            let pid: pid_t = property(id, kAudioProcessPropertyPID, -1)
            guard pid > 0 else { return nil }
            let running: UInt32 = property(id, kAudioProcessPropertyIsRunningOutput, 0)
            return Process(object: id, pid: pid, audible: running != 0)
        }
    }

    static func property<T>(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector, _ fallback: T) -> T {
        var addr = AudioObjectPropertyAddress(mSelector: selector, mScope: kAudioObjectPropertyScopeGlobal,
                                              mElement: kAudioObjectPropertyElementMain)
        var value = fallback
        var size = UInt32(MemoryLayout<T>.size)
        return AudioObjectGetPropertyData(object, &addr, 0, nil, &size, &value) == noErr ? value : fallback
    }
}

/// Which app a process belongs to: the outermost .app it runs from (so helpers inside Discord.app are Discord),
/// or its own executable for programs outside a bundle.
enum AppIdentity {
    static func key(for pid: pid_t) -> String? {
        var buf = [CChar](repeating: 0, count: 4096)
        guard proc_pidpath(pid, &buf, UInt32(buf.count)) > 0 else { return nil }
        let path = String(cString: buf)
        if let r = path.range(of: ".app/") { return String(path[..<r.lowerBound]) + ".app" }
        return path
    }

    /// "Discord", or for a program without a bundle its window's title ("Minecraft 1.21.4"), else its file name.
    static func name(key: String, pid: pid_t) -> String {
        if key.hasSuffix(".app") {
            if let app = NSWorkspace.shared.runningApplications.first(where: { $0.bundleURL?.path == key }),
               let name = app.localizedName, !name.isEmpty { return name }
            return URL(fileURLWithPath: key).deletingPathExtension().lastPathComponent
        }
        if let title = windowTitle(pid) { return title }
        return URL(fileURLWithPath: key).lastPathComponent
    }

    private static func windowTitle(_ pid: pid_t) -> String? {
        guard let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID)
                as? [[String: Any]] else { return nil }
        for w in windows where (w[kCGWindowOwnerPID as String] as? pid_t) == pid && (w[kCGWindowLayer as String] as? Int) == 0 {
            if let title = w[kCGWindowName as String] as? String, !title.isEmpty { return String(title.prefix(40)) }
        }
        return nil
    }
}

/// One app's sound: a private process tap on the app's processes, read through a private aggregate device
/// and encoded to AAC as it arrives.
final class AppTap: @unchecked Sendable {
    let track: AudioTrack
    let objects: Set<AudioObjectID>
    private var tapID = AudioObjectID(kAudioObjectUnknown)
    private var deviceID = AudioObjectID(kAudioObjectUnknown)
    private var procID: AudioDeviceIOProcID?
    private var rate = 0.0
    private let queue: DispatchQueue

    init(objects: Set<AudioObjectID>, track: AudioTrack, onSample: @escaping @Sendable (CMSampleBuffer, AudioTrack) -> Void) throws {
        self.track = track
        self.objects = objects
        let name = track.name(main: "")
        queue = DispatchQueue(label: "rewind.app-audio.\(name)", qos: .userInteractive)

        let desc = CATapDescription(stereoMixdownOfProcesses: objects.sorted())
        desc.name = "Rewind: \(name)"
        desc.isPrivate = true
        desc.muteBehavior = .unmuted
        var tap = AudioObjectID(kAudioObjectUnknown)
        try Self.check(AudioHardwareCreateProcessTap(desc, &tap), "Couldn't tap \(name)'s sound")
        tapID = tap

        var description: [String: Any] = [
            kAudioAggregateDeviceNameKey: "Rewind: \(name)",
            kAudioAggregateDeviceUIDKey: UUID().uuidString,
            kAudioAggregateDeviceIsPrivateKey: true,
            kAudioAggregateDeviceIsStackedKey: false,
            kAudioAggregateDeviceTapAutoStartKey: true,
            kAudioAggregateDeviceTapListKey: [[kAudioSubTapDriftCompensationKey: true, kAudioSubTapUIDKey: desc.uuid.uuidString]],
        ]
        // The speakers keep the device's clock. Not a headset: its microphone would come along, ahead of the app's sound.
        if let output = Self.defaultOutputUID() {
            description[kAudioAggregateDeviceMainSubDeviceKey] = output
            description[kAudioAggregateDeviceSubDeviceListKey] = [[kAudioSubDeviceUIDKey: output]]
        }
        var device = AudioObjectID(kAudioObjectUnknown)
        do { try Self.check(AudioHardwareCreateAggregateDevice(description as CFDictionary, &device), "Couldn't read \(name)'s sound") }
        catch { stop(); throw error }
        deviceID = device

        // The sound comes at the device's rate, which isn't always the one the tap itself gives.
        guard var asbd = Self.inputFormat(device), asbd.mSampleRate > 0, let format = AVAudioFormat(streamDescription: &asbd) else {
            stop()
            throw RewindError("Couldn't read \(name)'s sound format.")
        }
        rate = asbd.mSampleRate
        let encoder: AACTrackEncoder
        // Always 48 kHz: a file's track can't change when the device does.
        do { encoder = try AACTrackEncoder(input: format, rate: 48_000) } catch { stop(); throw error }

        let track = self.track
        var proc: AudioDeviceIOProcID?
        let status = AudioDeviceCreateIOProcIDWithBlock(&proc, device, queue) { _, input, inputTime, _, _ in
            guard let buffer = Self.copy(input, format: format) else { return }
            let t = inputTime.pointee
            let pts = t.mFlags.contains(.hostTimeValid)
                ? CMClockMakeHostTimeFromSystemUnits(t.mHostTime) : CMClockGetTime(CMClockGetHostTimeClock())
            for sample in encoder.encode(buffer, pts: pts) { onSample(sample, track) }
        }
        do {
            try Self.check(status, "Couldn't read \(name)'s sound")
            procID = proc
            try Self.check(AudioDeviceStart(device, proc), "Couldn't start reading \(name)'s sound")
        } catch { stop(); throw error }
    }

    /// False once the device runs at another rate (a headset going into a call), or is gone.
    var isCurrent: Bool { Self.inputFormat(deviceID)?.mSampleRate == rate }

    func stop() {
        if deviceID != kAudioObjectUnknown {
            if let procID {
                AudioDeviceStop(deviceID, procID)
                AudioDeviceDestroyIOProcID(deviceID, procID)
            }
            AudioHardwareDestroyAggregateDevice(deviceID)
            deviceID = AudioObjectID(kAudioObjectUnknown)
        }
        procID = nil
        if tapID != kAudioObjectUnknown {
            AudioHardwareDestroyProcessTap(tapID)
            tapID = AudioObjectID(kAudioObjectUnknown)
        }
    }

    /// The input copied out of Core Audio's buffer, which is only valid during the callback.
    private static func copy(_ input: UnsafePointer<AudioBufferList>, format: AVAudioFormat) -> AVAudioPCMBuffer? {
        let src = UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: input))
        let bytesPerFrame = format.streamDescription.pointee.mBytesPerFrame
        guard src.count > 0, bytesPerFrame > 0 else { return nil }
        let frames = src[0].mDataByteSize / bytesPerFrame
        guard frames > 0, let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: frames) else { return nil }
        buffer.frameLength = frames
        let dst = UnsafeMutableAudioBufferListPointer(buffer.mutableAudioBufferList)
        for i in 0..<min(src.count, dst.count) {
            guard let from = src[i].mData, let to = dst[i].mData else { continue }
            memcpy(to, from, Int(min(src[i].mDataByteSize, dst[i].mDataByteSize)))
        }
        return buffer
    }

    private static func inputs(_ device: AudioObjectID) -> [AudioObjectID] {
        var addr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyStreams, mScope: kAudioObjectPropertyScopeInput,
                                              mElement: kAudioObjectPropertyElementMain)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(device, &addr, 0, nil, &size) == noErr, size > 0 else { return [] }
        var ids = [AudioObjectID](repeating: 0, count: Int(size) / MemoryLayout<AudioObjectID>.size)
        return AudioObjectGetPropertyData(device, &addr, 0, nil, &size, &ids) == noErr ? ids : []
    }

    /// What the tap's device hands over. The tap is its only input.
    private static func inputFormat(_ device: AudioObjectID) -> AudioStreamBasicDescription? {
        inputs(device).first.map { AudioProcesses.property($0, kAudioStreamPropertyVirtualFormat, AudioStreamBasicDescription()) }
    }

    /// nil when it has a microphone.
    private static func defaultOutputUID() -> String? {
        let device: AudioObjectID = AudioProcesses.property(AudioObjectID(kAudioObjectSystemObject),
                                                            kAudioHardwarePropertyDefaultSystemOutputDevice, AudioObjectID(0))
        guard device != 0, inputs(device).isEmpty else { return nil }
        var addr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyDeviceUID, mScope: kAudioObjectPropertyScopeGlobal,
                                              mElement: kAudioObjectPropertyElementMain)
        var uid: Unmanaged<CFString>?
        var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard AudioObjectGetPropertyData(device, &addr, 0, nil, &size, &uid) == noErr, let uid else { return nil }
        return uid.takeRetainedValue() as String
    }

    private static func check(_ status: OSStatus, _ what: String) throws {
        guard status == noErr else {
            throw RewindError(status == kAudioHardwareIllegalOperationError || status == -1
                ? "\(what): Rewind isn't allowed to record other apps' sound (System Settings → Privacy & Security)."
                : "\(what) (error \(status)).")
        }
    }
}

/// Encodes one track's sound to AAC as it arrives, so app tracks take a tenth of the memory raw sound would
/// in the replay buffer. Its sample buffers carry the encoder's magic cookie, so they can be written to an
/// MP4 as they are.
final class AACTrackEncoder: @unchecked Sendable {
    private let converter: AVAudioConverter
    private let output: AVAudioFormat
    private let formatDescription: CMAudioFormatDescription
    private let inputRate: Double
    private var pending: [AVAudioPCMBuffer] = []
    private var start: CMTime?
    private var inputFrames: Int64 = 0   // since `start`
    private var outputFrames: Int64 = 0  // packets written × 1024, since `start`

    /// `like`: an earlier encoder with the same output, whose sound this one continues in the same file.
    init(input: AVAudioFormat, rate: Double? = nil, channels: Int = 2, bitRate: Int = 128_000, like: AACTrackEncoder? = nil) throws {
        inputRate = input.sampleRate
        let rate = rate ?? min(input.sampleRate, 48_000)
        guard let out = AVAudioFormat(settings: [AVFormatIDKey: kAudioFormatMPEG4AAC, AVSampleRateKey: rate, AVNumberOfChannelsKey: channels]),
              let conv = AVAudioConverter(from: input, to: out) else {
            throw RewindError("Couldn't set up an AAC encoder for \(Int(input.sampleRate)) Hz sound.")
        }
        conv.bitRate = bitRate
        converter = conv
        output = conv.outputFormat
        if let like { formatDescription = like.formatDescription; return } // a file's track takes only one
        // The encoder's own description, with 1024 frames per packet (without it the packets have no timing).
        var asbd = conv.outputFormat.streamDescription.pointee
        if asbd.mFramesPerPacket == 0 { asbd.mFramesPerPacket = 1024 }
        var desc: CMAudioFormatDescription?
        let cookie = conv.magicCookie ?? Data()
        let status = cookie.withUnsafeBytes { raw in
            CMAudioFormatDescriptionCreate(allocator: kCFAllocatorDefault, asbd: &asbd, layoutSize: 0, layout: nil,
                                           magicCookieSize: raw.count, magicCookie: raw.baseAddress, extensions: nil,
                                           formatDescriptionOut: &desc)
        }
        guard status == noErr, let desc else { throw RewindError("Couldn't describe the AAC sound (\(status)).") }
        formatDescription = desc
    }

    func encode(_ buffer: AVAudioPCMBuffer, pts: CMTime) -> [CMSampleBuffer] {
        // A gap (the app went quiet and Core Audio stopped calling) or a jump: start the timeline over.
        if let start {
            let expected = start.seconds + Double(inputFrames) / inputRate
            if abs(pts.seconds - expected) > 0.25 { reset() }
        }
        if start == nil {
            start = pts
            inputFrames = 0
            outputFrames = -Int64(converter.primeInfo.leadingFrames) // the encoder's priming isn't real sound
        }
        inputFrames += Int64(buffer.frameLength)
        pending.append(buffer)

        var samples: [CMSampleBuffer] = []
        while true {
            let packets = AVAudioCompressedBuffer(format: output, packetCapacity: 8, maximumPacketSize: max(converter.maximumOutputPacketSize, 1536))
            var error: NSError?
            let status = converter.convert(to: packets, error: &error) { [weak self] _, inputStatus in
                guard let self, !self.pending.isEmpty else { inputStatus.pointee = .noDataNow; return nil }
                inputStatus.pointee = .haveData
                return self.pending.removeFirst()
            }
            if packets.packetCount > 0, let s = sample(packets) { samples.append(s) }
            if status != .haveData || packets.packetCount == 0 { break }
        }
        return samples
    }

    private func reset() {
        converter.reset()
        pending.removeAll()
        start = nil
    }

    private func sample(_ packets: AVAudioCompressedBuffer) -> CMSampleBuffer? {
        guard let start, let descriptions = packets.packetDescriptions else { return nil }
        let count = Int(packets.packetCount), bytes = Int(packets.byteLength)
        var block: CMBlockBuffer?
        guard CMBlockBufferCreateWithMemoryBlock(allocator: kCFAllocatorDefault, memoryBlock: nil, blockLength: bytes,
                                                 blockAllocator: kCFAllocatorDefault, customBlockSource: nil, offsetToData: 0,
                                                 dataLength: bytes, flags: 0, blockBufferOut: &block) == noErr, let block,
              CMBlockBufferReplaceDataBytes(with: packets.data, blockBuffer: block, offsetIntoDestination: 0, dataLength: bytes) == noErr
        else { return nil }
        let rate = Int32(output.sampleRate)
        let pts = start + CMTime(value: outputFrames, timescale: rate)
        outputFrames += Int64(count) * 1024
        var sample: CMSampleBuffer?
        guard CMAudioSampleBufferCreateReadyWithPacketDescriptions(allocator: kCFAllocatorDefault, dataBuffer: block,
                                                                   formatDescription: formatDescription, sampleCount: count,
                                                                   presentationTimeStamp: pts, packetDescriptions: descriptions,
                                                                   sampleBufferOut: &sample) == noErr, let sample else { return nil }
        Self.noteWarmUp(sample)
        return sample
    }

    /// A packet of silence, by number of channels.
    static let silentPacket: [UInt32: Data] = {
        var found: [UInt32: Data] = [:]
        for channels: UInt32 in 1...2 {
            guard let format = AVAudioFormat(standardFormatWithSampleRate: 48_000, channels: channels),
                  let quiet = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: 48_000),
                  let encoder = try? AACTrackEncoder(input: format, rate: 48_000, channels: Int(channels)) else { continue }
            quiet.frameLength = quiet.frameCapacity
            for buffer in UnsafeMutableAudioBufferListPointer(quiet.mutableAudioBufferList) { memset(buffer.mData!, 0, Int(buffer.mDataByteSize)) }
            // The last one: the encoder has settled by then.
            guard let last = encoder.encode(quiet, pts: .zero).last, let size = try? last.sampleSizes().last,
                  let data = try? last.dataBuffer?.dataBytes() else { continue }
            found[channels] = data.suffix(size)
        }
        return found
    }()

    /// Says a decoder needs one packet to get going. AVAssetWriter only writes the warm-up down (markingWarmUp) with
    /// both of these, as Apple's own encoder sets them. The second isn't documented; the self-test checks the result.
    static func noteWarmUp(_ sample: CMSampleBuffer) {
        CMSetAttachment(sample, key: kCMSampleBufferAttachmentKey_GradualDecoderRefresh, value: 1 as CFNumber,
                        attachmentMode: kCMAttachmentMode_ShouldPropagate)
        CMSetAttachment(sample, key: "IsGradualDecoderRefreshAuthoritative" as CFString, value: kCFBooleanTrue,
                        attachmentMode: kCMAttachmentMode_ShouldPropagate)
    }
}

/// Compresses system sound or the microphone as it arrives, so a replay doesn't hold it raw (23 MB a minute).
/// Used from the capture's audio queue only.
final class SoundCompressor {
    private var encoder: AACTrackEncoder?
    private var format: CMFormatDescription?
    private var channels = 2
    private var raw = false

    func compress(_ sample: CMSampleBuffer) -> [CMSampleBuffer] {
        guard let fmt = sample.formatDescription, sample.numSamples > 0 else { return [] }
        if !raw, format != fmt { // the first sound, or the microphone changed
            let count = CMAudioFormatDescriptionGetStreamBasicDescription(fmt).map { Int($0.pointee.mChannelsPerFrame) } ?? 0
            if format == nil { channels = min(max(count, 1), 2) } // a file's track can't change after that
            format = fmt
            do {
                guard 1...2 ~= count else { throw RewindError("\(count) channels") }
                encoder = try AACTrackEncoder(input: AVAudioFormat(cmAudioFormatDescription: fmt), rate: 48_000, channels: channels,
                                              bitRate: channels == 1 ? 96_000 : 192_000, like: encoder)
            } catch {
                Log.error("compressing sound as it arrives", error)
                raw = encoder == nil // kept uncompressed, as files can take either but not both
                encoder = nil
            }
        }
        if raw { return sample.deepCopyAudio().map { [$0] } ?? [] }
        guard let encoder, let format,
              let pcm = AVAudioPCMBuffer(pcmFormat: AVAudioFormat(cmAudioFormatDescription: format), frameCapacity: AVAudioFrameCount(sample.numSamples))
        else { return [] }
        pcm.frameLength = pcm.frameCapacity
        guard CMSampleBufferCopyPCMDataIntoAudioBufferList(sample, at: 0, frameCount: Int32(sample.numSamples), into: pcm.mutableAudioBufferList) == noErr
        else { return [] }
        return encoder.encode(pcm, pts: sample.presentationTimeStamp)
    }
}

/// Puts one sound track's packets in a file. Files hold AAC packets back to back whatever their times say, so without
/// this a gap (an app that went quiet) would close up, and everything after it would play too early.
struct SoundTimeline {
    private var warmUp = CMSampleBuffer.aacWarmUp
    private var end: CMTime?

    /// `sample` as it goes in the file: marked as warm-up at the start, with silence in front after a gap.
    /// nil when its time is already taken.
    mutating func place(_ sample: CMSampleBuffer) -> CMSampleBuffer? {
        guard sample.isAAC, let rate = sample.formatDescription?.audioStreamBasicDescription?.mSampleRate else { return sample }
        var sample = sample
        let start = end ?? sample.presentationTimeStamp
        let gap = Int(((sample.presentationTimeStamp - start).seconds * rate / 1024).rounded()) // what's left over is under half a packet
        guard gap >= 0 else { return nil }
        if gap > 0 {
            do { sample = try sample.after(silentPackets: gap, from: start) }
            catch { Log.error("a gap in the sound", error) } // early sound is better than no clip
        }
        end = start + CMTime(value: Int64(sample.numSamples) * 1024, timescale: Int32(rate))
        return sample.markingWarmUp(&warmUp)
    }
}

extension CMSampleBuffer {
    /// For the start of a file's track. The first 2112 samples of AAC are the encoder warming up; `left` counts down
    /// what's still to be marked as that. Without it only Apple's players skip them, and in others the track is 44 ms late.
    func markingWarmUp(_ left: inout Int64) -> CMSampleBuffer {
        var copy: CMSampleBuffer?
        guard left > 0, isAAC, let rate = formatDescription?.audioStreamBasicDescription?.mSampleRate,
              CMSampleBufferCreateCopy(allocator: kCFAllocatorDefault, sampleBuffer: self, sampleBufferOut: &copy) == noErr, let copy else { return self }
        let part = min(left, Int64(numSamples) * 1024) // a buffer can't be marked past its own end
        left -= part
        CMSetAttachment(copy, key: kCMSampleBufferAttachmentKey_TrimDurationAtStart,
                        value: CMTimeCopyAsDictionary(CMTime(value: part, timescale: Int32(rate)), allocator: kCFAllocatorDefault),
                        attachmentMode: kCMAttachmentMode_ShouldPropagate)
        return copy
    }
    static let aacWarmUp: Int64 = 2112

    /// The same packets with silent ones before them, in one buffer that starts at `start`.
    fileprivate func after(silentPackets count: Int, from start: CMTime) throws -> CMSampleBuffer {
        guard let format = formatDescription, let data = try dataBuffer?.dataBytes(),
              let silent = AACTrackEncoder.silentPacket[format.audioStreamBasicDescription?.mChannelsPerFrame ?? 0] else {
            throw RewindError("Couldn't fill a gap in the sound.")
        }
        var bytes = Data(capacity: silent.count * count + data.count)
        for _ in 0..<count { bytes.append(silent) }
        bytes.append(data)
        var offset: Int64 = 0
        let packets = (Array(repeating: silent.count, count: count) + (try sampleSizes())).map { size in
            defer { offset += Int64(size) }
            return AudioStreamPacketDescription(mStartOffset: offset, mVariableFramesInPacket: 0, mDataByteSize: UInt32(size))
        }
        let block = try CMBlockBuffer(length: bytes.count)
        try bytes.withUnsafeBytes { try block.replaceDataBytes(with: $0) }
        var out: CMSampleBuffer?
        let status = CMAudioSampleBufferCreateReadyWithPacketDescriptions(allocator: kCFAllocatorDefault, dataBuffer: block, formatDescription: format,
                                                                          sampleCount: packets.count, presentationTimeStamp: start,
                                                                          packetDescriptions: packets, sampleBufferOut: &out)
        guard status == noErr, let out else { throw RewindError("Couldn't fill a gap in the sound (\(status)).") }
        AACTrackEncoder.noteWarmUp(out)
        return out
    }

    /// Already AAC: written to files as it is.
    var isAAC: Bool {
        formatDescription.map { CMFormatDescriptionGetMediaSubType($0) == kAudioFormatMPEG4AAC } ?? false
    }
}
