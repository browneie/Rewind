import Foundation

/// A small MPEG-1 Layer III (MP3) encoder: constant bitrate, long blocks, stereo (mid/side when the channels are
/// alike) or mono, at 32, 44.1 or 48 kHz. macOS has no MP3 encoder of its own. It's deliberately simple: no
/// psychoacoustic model and no bit reservoir, just the filterbank, one step size per frame (the format's own
/// 3/4-power quantizer) and the best Huffman tables, which at 192 kbps is plenty for game clips. Every decoder
/// tried (Apple's, ffmpeg's, mpg123) plays it back. The Windows app has the same encoder (MP3Encoder.cs).
final class MP3Encoder {
    let sampleRate: Int
    let channels: Int
    let bitrate: Int

    private static let bitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320]
    private let bitrateIndex: Int
    private let rateIndex: Int
    private let sfb: [Int]
    /// Coefficients above this are dropped: there's no room for them at this bitrate, and they can't be heard much.
    private let cutoff: Int
    private var padRemainder = 0

    private var state: [Channel]
    /// Samples waiting for the next frame, per channel.
    private var pending: [[Float]]
    private var out = Data()

    /// `bitrate` in kbps: 32–320.
    init(sampleRate: Int, channels: Int, bitrate: Int = 192) {
        self.sampleRate = [32_000, 44_100, 48_000].contains(sampleRate) ? sampleRate : 48_000
        self.channels = channels >= 2 ? 2 : 1
        let kbps = Self.bitrates.contains(bitrate) && bitrate > 0 ? bitrate : 192
        self.bitrate = kbps
        bitrateIndex = Self.bitrates.firstIndex(of: kbps)!
        rateIndex = [44_100: 0, 48_000: 1, 32_000: 2][self.sampleRate]!
        sfb = MP3Tables.sfbLong[self.sampleRate]!
        let perChannel = Double(kbps) / Double(self.channels)
        let cutHz = perChannel >= 96 ? 17_000.0 : perChannel >= 64 ? 15_000 : 11_000
        cutoff = min(576, Int(cutHz / (Double(self.sampleRate) / 2) * 576))
        state = (0..<self.channels).map { _ in Channel() }
        pending = Array(repeating: [], count: self.channels)
    }

    /// Adds interleaved samples (-1...1). Returns the MP3 frames finished so far.
    func encode(_ samples: UnsafePointer<Float>, frames: Int) -> Data {
        for c in 0..<channels {
            pending[c].reserveCapacity(pending[c].count + frames)
            for i in 0..<frames { pending[c].append(samples[i * channels + c]) }
        }
        while pending[0].count >= 1152 { frame() }
        return take()
    }

    /// Encodes what's left, padded with silence, plus one more frame for the filterbank's delay.
    func finish() -> Data {
        let missing = (1152 - pending[0].count % 1152) % 1152 + 1152
        for c in 0..<channels { pending[c].append(contentsOf: repeatElement(0, count: missing)) }
        while pending[0].count >= 1152 { frame() }
        return take()
    }

    private func take() -> Data {
        let d = out
        out = Data()
        return d
    }

    // MARK: Frames

    private func frame() {
        // 1152 samples per frame: 144 × bitrate / sample rate bytes, one byte more now and then at 44.1 kHz.
        let num = 144 * bitrate * 1000
        var bytes = num / sampleRate
        padRemainder += num % sampleRate
        var padding = 0
        if padRemainder >= sampleRate { padRemainder -= sampleRate; padding = 1; bytes += 1 }
        let sideBytes = channels == 2 ? 32 : 17
        let mainBits = (bytes - 4 - sideBytes) * 8

        var spectra: [[[Double]]] = (0..<2).map { g in
            (0..<channels).map { c in state[c].granule(Array(pending[c][(g * 576)..<(g * 576 + 576)])) }
        }
        for c in 0..<channels { pending[c].removeFirst(1152) }
        // Mid/side when the two channels are much alike (game audio often is): the side channel then costs
        // almost nothing, leaving the bits for the mid.
        var midSide = false
        if channels == 2 {
            var mid = 0.0, side = 0.0
            for g in 0..<2 {
                for i in 0..<cutoff {
                    let l = spectra[g][0][i], r = spectra[g][1][i]
                    mid += (l + r) * (l + r); side += (l - r) * (l - r)
                }
            }
            midSide = side < mid * Self.midSideThreshold
            if midSide {
                let k = 1 / 2.0.squareRoot()
                for g in 0..<2 {
                    for i in 0..<576 {
                        let l = spectra[g][0][i], r = spectra[g][1][i]
                        spectra[g][0][i] = (l + r) * k; spectra[g][1][i] = (l - r) * k
                    }
                }
            }
        }
        // One step size for the whole frame, the finest whose bits fit: quantization noise ends up even across
        // both granules and channels, so loud parts get the bits they need.
        let parts = spectra.flatMap { $0 }
        var lo = 0, hi = 255
        var best = parts.map { _ in Granule() }
        while lo <= hi {
            let gain = (lo + hi) / 2
            if let trial = quantize(parts, gain: gain, budget: mainBits) {
                best = trial
                hi = gain - 1
            } else {
                lo = gain + 1
            }
        }
        let granules: [[Granule]] = (0..<2).map { g in (0..<channels).map { c in best[g * channels + c] } }

        var w = BitWriter()
        // Header: sync, MPEG-1, Layer III, no CRC.
        w.put(0x7FF, 11); w.put(3, 2); w.put(1, 2); w.put(1, 1)
        w.put(bitrateIndex, 4); w.put(rateIndex, 2); w.put(padding, 1); w.put(0, 1)
        w.put(channels == 2 ? (midSide ? 1 : 0) : 3, 2); w.put(midSide ? 2 : 0, 2); w.put(0, 1); w.put(1, 1); w.put(0, 2)
        // Side info.
        w.put(0, 9) // main_data_begin: no bit reservoir
        w.put(0, channels == 2 ? 3 : 5)
        for _ in 0..<channels { w.put(0, 4) } // scfsi
        for g in 0..<2 {
            for c in 0..<channels {
                let gr = granules[g][c]
                w.put(gr.bits, 12); w.put(gr.bigValues, 9); w.put(gr.globalGain, 8)
                w.put(0, 4) // scalefac_compress: no scale factors
                w.put(0, 1) // window_switching_flag: long blocks
                for t in gr.tables { w.put(t, 5) }
                w.put(gr.region0, 4); w.put(gr.region1, 3)
                w.put(0, 1); w.put(0, 1) // preflag, scalefac_scale
                w.put(gr.quadB ? 1 : 0, 1)
            }
        }
        for g in 0..<2 { for c in 0..<channels { write(granules[g][c], to: &w) } }
        let used = w.count
        let total = bytes * 8
        assert(used <= total, "MP3 frame overflow")
        w.put(0, total - used) // the rest is ancillary data
        out.append(contentsOf: w.bytes)
    }

    // MARK: Filterbank

    private final class Channel {
        /// The polyphase filter's input, newest first.
        var x = [Double](repeating: 0, count: 512)
        /// The previous granule's subband samples, for the MDCT's overlap.
        var previous = [[Double]](repeating: [Double](repeating: 0, count: 18), count: 32)

        static let analysisWindow: [Double] = {
            // The prototype h (512 taps, symmetric) from the table; Layer III's analysis window C is h with its sign
            // flipped on every other block of 64, scaled so a full-scale input decodes back to full scale.
            let p = MP3Tables.window.map { Double($0) / 65536 }
            var c = [Double](repeating: 0, count: 512)
            for i in 0..<512 {
                let h = i <= 256 ? p[i] : p[512 - i]
                c[i] = (i / 64) % 2 == 1 ? -h : h
            }
            return c.map { $0 / 32 }
        }()

        static let matrix: [[Double]] = (0..<32).map { k in
            (0..<64).map { (i: Int) -> Double in cos(Double((2 * k + 1) * (i - 16)) * Double.pi / 64) }
        }

        static let mdctWindow: [Double] = (0..<36).map { (i: Int) -> Double in sin(Double.pi / 36 * (Double(i) + 0.5)) }
        static let mdctCos: [[Double]] = (0..<18).map { (m: Int) -> [Double] in
            (0..<36).map { (i: Int) -> Double in
                let arg: Double = Double.pi / 72 * Double(2 * i + 19) * Double(2 * m + 1)
                return cos(arg)
            }
        }
        static let alias: [(cs: Double, ca: Double)] = [-0.6, -0.535, -0.33, -0.185, -0.095, -0.041, -0.0142, -0.0037].map { (c: Double) in
            let s = (1 + c * c).squareRoot()
            return (1 / s, c / s)
        }

        /// 576 samples → 576 frequency lines.
        func granule(_ input: [Float]) -> [Double] {
            var sub = [[Double]](repeating: [Double](repeating: 0, count: 18), count: 32) // [band][time]
            var y = [Double](repeating: 0, count: 64)
            let c = Self.analysisWindow
            for t in 0..<18 {
                for i in stride(from: 511, through: 32, by: -1) { x[i] = x[i - 32] }
                for i in 0..<32 { x[31 - i] = Double(input[t * 32 + i]) }
                for i in 0..<64 {
                    var s = 0.0
                    for j in 0..<8 { s += c[i + 64 * j] * x[i + 64 * j] }
                    y[i] = s
                }
                for k in 0..<32 {
                    let m = Self.matrix[k]
                    var s = 0.0
                    for i in 0..<64 { s += m[i] * y[i] }
                    // Every other sample of the odd bands is inverted, as the format expects.
                    sub[k][t] = k % 2 == 1 && t % 2 == 1 ? -s : s
                }
            }
            var xr = [Double](repeating: 0, count: 576)
            var z = [Double](repeating: 0, count: 36)
            for k in 0..<32 {
                for i in 0..<18 { z[i] = previous[k][i] * Self.mdctWindow[i]; z[i + 18] = sub[k][i] * Self.mdctWindow[i + 18] }
                for m in 0..<18 {
                    let cosRow = Self.mdctCos[m]
                    var s = 0.0
                    for i in 0..<36 { s += z[i] * cosRow[i] }
                    xr[k * 18 + m] = s / 9 // the decoder's inverse transform doesn't divide, so this does
                }
                previous[k] = sub[k]
            }
            // Alias reduction between neighbouring bands (the decoder undoes it).
            for k in 1..<32 {
                for i in 0..<8 {
                    let a = xr[k * 18 - 1 - i], b = xr[k * 18 + i]
                    let (cs, ca) = Self.alias[i]
                    xr[k * 18 - 1 - i] = a * cs + b * ca
                    xr[k * 18 + i] = b * cs - a * ca
                }
            }
            return xr
        }
    }

    // MARK: Quantizing and coding

    private struct Granule {
        var ix = [Int](repeating: 0, count: 576)
        var negative = [Bool](repeating: false, count: 576)
        var bits = 0, bigValues = 0, globalGain = 210, count1 = 0
        var tables = [0, 0, 0], region0 = 0, region1 = 0, quadB = false
    }

    private static let midSideThreshold = 0.5

    /// Every part quantized at `gain`, or nil if they don't fit in `budget` bits (or one part in its 4095).
    private func quantize(_ parts: [[Double]], gain: Int, budget: Int) -> [Granule]? {
        var out: [Granule] = []
        var total = 0
        for xr in parts {
            var peak = 0.0
            for i in 0..<cutoff { peak = max(peak, abs(xr[i])) }
            if peak < 1e-9 { out.append(Granule()); continue } // silence: no bits at all
            guard var g = quantized(xr, gain: gain), layout(&g) else { return nil }
            for i in 0..<cutoff where xr[i] < 0 { g.negative[i] = true }
            total += g.bits
            if total > budget { return nil }
            out.append(g)
        }
        return out
    }

    private func quantized(_ xr: [Double], gain: Int) -> Granule? {
        var g = Granule()
        g.globalGain = gain
        let step = pow(2, -Double(gain - 210) / 4)
        for i in 0..<cutoff {
            let v = Int(pow(abs(xr[i]) * step, 0.75) + 0.4054)
            if v > 8191 + 15 { return nil }
            g.ix[i] = v
        }
        return g
    }

    /// Splits the spectrum into big values, count1 and zeros, picks regions and tables, and counts the bits.
    /// False if it can't be coded.
    private func layout(_ g: inout Granule) -> Bool {
        let ix = g.ix
        var i = 576
        while i > 1 && ix[i - 1] == 0 && ix[i - 2] == 0 { i -= 2 }
        var count1 = 0
        while i > 3 && ix[i - 1] <= 1 && ix[i - 2] <= 1 && ix[i - 3] <= 1 && ix[i - 4] <= 1 { count1 += 1; i -= 4 }
        g.bigValues = i / 2
        g.count1 = count1
        let end = i

        // Count1 bits for both tables.
        var bitsA = 0, bitsB = 0
        for q in 0..<count1 {
            let o = end + q * 4
            let idx = ix[o] * 8 + ix[o + 1] * 4 + ix[o + 2] * 2 + ix[o + 3]
            let signs = ix[o] + ix[o + 1] + ix[o + 2] + ix[o + 3]
            bitsA += Int(MP3Tables.quadALens[idx]) + signs
            bitsB += 4 + signs
        }
        g.quadB = bitsB < bitsA

        // Big values: the cost of each band (cut off at `end`) for each table, then the best split into 3 regions
        // (region boundaries are always band edges).
        var edges = sfb.map { min($0, end) }
        edges[22] = end
        var bandPeak = [Int](repeating: 0, count: 22)
        var bandCost = [[Int]](repeating: [Int](repeating: 0, count: 32), count: 22)
        for b in 0..<22 where edges[b + 1] > edges[b] {
            var peak = 0
            for i in edges[b]..<edges[b + 1] { peak = max(peak, ix[i]) }
            bandPeak[b] = peak
            for t in Self.allTables where Self.fits(t, peak) {
                bandCost[b][t] = Self.pairBits(ix, edges[b], edges[b + 1], table: t)
            }
        }
        func cost(_ b0: Int, _ b1: Int) -> (table: Int, bits: Int) {
            var peak = 0
            for b in b0..<max(b0, b1) { peak = max(peak, bandPeak[b]) }
            if peak == 0 { return (0, 0) }
            var best = (table: 0, bits: Int.max)
            for t in Self.candidates(peak) {
                var bits = 0
                for b in b0..<b1 { bits += bandCost[b][t] }
                if bits < best.bits { best = (t, bits) }
            }
            return best
        }
        var bestBits = Int.max, best = (r0: 0, r1: 0, t: [0, 0, 0])
        for r0 in 0...15 {
            let a = min(r0 + 1, 22)
            let c0 = cost(0, a)
            if c0.bits >= bestBits { continue }
            for r1 in 0...7 where r0 + r1 + 2 <= 22 {
                let b = r0 + r1 + 2
                let c1 = cost(a, b), c2 = cost(b, 22)
                let total = c0.bits + c1.bits + c2.bits
                if total < bestBits {
                    bestBits = total
                    best = (r0, r1, [c0.table, c1.table, c2.table])
                }
                if edges[b] >= end { break }
            }
            if edges[a] >= end { break }
        }
        if bestBits == Int.max { return false }
        g.region0 = best.r0; g.region1 = best.r1; g.tables = best.t
        g.bits = bestBits + (g.quadB ? bitsB : bitsA)
        return g.bits < 4096
    }

    private static let allTables = [1, 2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15] + Array(16...31)

    private static func fits(_ table: Int, _ peak: Int) -> Bool {
        if table >= 16 { return peak < 15 || (1 << linbits[table]!) - 1 >= peak - 15 }
        return peak < codes(table).size
    }

    private static let linbits: [Int: Int] = [16: 1, 17: 2, 18: 3, 19: 4, 20: 6, 21: 8, 22: 10, 23: 13,
                                              24: 4, 25: 5, 26: 6, 27: 7, 28: 8, 29: 9, 30: 11, 31: 13]

    /// Tables that can code values up to `peak`.
    private static func candidates(_ peak: Int) -> [Int] {
        switch peak {
        case 1: return [1, 2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15]
        case 2: return [2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15]
        case 3: return [5, 6, 7, 8, 9, 10, 11, 12, 13, 15]
        case 4...5: return [7, 8, 9, 10, 11, 12, 13, 15]
        case 6...7: return [10, 11, 12, 13, 15]
        case 8...15: return [13, 15]
        default:
            let need = peak - 15
            let a = (16...23).first { (1 << linbits[$0]!) - 1 >= need }
            let b = (24...31).first { (1 << linbits[$0]!) - 1 >= need }
            return [a, b].compactMap { $0 }
        }
    }

    private static func codes(_ table: Int) -> (size: Int, codes: [UInt32], lens: [UInt8], linbits: Int) {
        let base = table >= 24 ? 24 : table >= 16 ? 16 : table
        let t = MP3Tables.pairs[base]!
        return (t.size, t.codes, t.lens, linbits[table] ?? 0)
    }

    private static func pairBits(_ ix: [Int], _ from: Int, _ to: Int, table: Int) -> Int {
        let t = codes(table)
        var bits = 0
        var i = from
        while i < to {
            var x = ix[i], y = ix[i + 1]
            if t.linbits > 0 {
                if x >= 15 { bits += t.linbits; x = 15 }
                if y >= 15 { bits += t.linbits; y = 15 }
            }
            bits += Int(t.lens[x * t.size + y]) + (x > 0 ? 1 : 0) + (y > 0 ? 1 : 0)
            i += 2
        }
        return bits
    }

    private func write(_ g: Granule, to w: inout BitWriter) {
        let start = w.count
        let end = g.bigValues * 2
        var bounds = sfb.map { min($0, end) }
        bounds[22] = end
        let a = bounds[g.region0 + 1], b = bounds[g.region0 + g.region1 + 2]
        for (r, range) in [(0, 0..<a), (1, a..<b), (2, b..<end)].map({ ($0.0, $0.1) }) where !range.isEmpty {
            let table = g.tables[r]
            if table == 0 { continue }
            let t = Self.codes(table)
            var i = range.lowerBound
            while i < range.upperBound {
                let x = g.ix[i], y = g.ix[i + 1]
                let cx = t.linbits > 0 ? min(x, 15) : x, cy = t.linbits > 0 ? min(y, 15) : y
                let k = cx * t.size + cy
                w.put(Int(t.codes[k]), Int(t.lens[k]))
                if t.linbits > 0 && x >= 15 { w.put(x - 15, t.linbits) }
                if x > 0 { w.put(g.negative[i] ? 1 : 0, 1) }
                if t.linbits > 0 && y >= 15 { w.put(y - 15, t.linbits) }
                if y > 0 { w.put(g.negative[i + 1] ? 1 : 0, 1) }
                i += 2
            }
        }
        for q in 0..<g.count1 {
            let o = end + q * 4
            let idx = g.ix[o] * 8 + g.ix[o + 1] * 4 + g.ix[o + 2] * 2 + g.ix[o + 3]
            if g.quadB { w.put(Int(MP3Tables.quadBCodes[idx]), Int(MP3Tables.quadBLens[idx])) } else { w.put(Int(MP3Tables.quadACodes[idx]), Int(MP3Tables.quadALens[idx])) }
            for j in 0..<4 where g.ix[o + j] > 0 { w.put(g.negative[o + j] ? 1 : 0, 1) }
        }
        assert(w.count - start == g.bits, "MP3 granule bit count mismatch")
    }
}

/// Writes bits most significant first.
private struct BitWriter {
    private(set) var bytes: [UInt8] = []
    private var acc: UInt64 = 0
    private var filled = 0
    private(set) var count = 0

    mutating func put(_ value: Int, _ n: Int) {
        var left = n
        while left > 0 {
            let take = min(left, 32)
            let shift = left - take
            let part = UInt64((value >> shift) & ((1 << take) - 1))
            acc = (acc << UInt64(take)) | part
            filled += take
            left -= take
            while filled >= 8 {
                filled -= 8
                bytes.append(UInt8((acc >> UInt64(filled)) & 0xFF))
            }
            acc &= (1 << UInt64(filled)) - 1
        }
        count += n
    }
}
