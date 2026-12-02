namespace Rewind;

/// A small MPEG-1 Layer III (MP3) encoder: constant bitrate, long blocks, stereo (mid/side when the channels are
/// alike) or mono, at 32, 44.1 or 48 kHz. Windows N editions have no MP3 encoder, and this is the same one the Mac
/// app uses (MP3Encoder.swift), so both make the same files. It's deliberately simple: no psychoacoustic model and
/// no bit reservoir, just the filterbank, one step size per frame (the format's own 3/4-power quantizer) and the
/// best Huffman tables, which at 192 kbps is plenty for game clips.
sealed class MP3Encoder
{
    public int SampleRate { get; }
    public int Channels { get; }
    public int Bitrate { get; }

    static readonly int[] Bitrates = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 };
    readonly int bitrateIndex, rateIndex, cutoff;
    readonly int[] sfb;
    int padRemainder;
    readonly Channel[] state;
    /// Samples waiting for the next frame, per channel.
    readonly List<float>[] pending;
    readonly MemoryStream output = new();

    /// `bitrate` in kbps: 32–320.
    public MP3Encoder(int sampleRate, int channels, int bitrate = 192)
    {
        SampleRate = sampleRate is 32_000 or 44_100 or 48_000 ? sampleRate : 48_000;
        Channels = channels >= 2 ? 2 : 1;
        Bitrate = bitrate > 0 && Bitrates.Contains(bitrate) ? bitrate : 192;
        bitrateIndex = Array.IndexOf(Bitrates, Bitrate);
        rateIndex = SampleRate switch { 44_100 => 0, 48_000 => 1, _ => 2 };
        sfb = MP3Tables.SfbLong[SampleRate];
        double perChannel = (double)Bitrate / Channels;
        double cutHz = perChannel >= 96 ? 17_000 : perChannel >= 64 ? 15_000 : 11_000;
        cutoff = Math.Min(576, (int)(cutHz / (SampleRate / 2.0) * 576));
        state = Enumerable.Range(0, Channels).Select(_ => new Channel()).ToArray();
        pending = Enumerable.Range(0, Channels).Select(_ => new List<float>()).ToArray();
    }

    /// Adds interleaved samples (-1...1). Returns the MP3 frames finished so far.
    public byte[] Encode(ReadOnlySpan<float> samples)
    {
        int frames = samples.Length / Channels;
        for (int c = 0; c < Channels; c++)
            for (int i = 0; i < frames; i++) pending[c].Add(samples[i * Channels + c]);
        while (pending[0].Count >= 1152) Frame();
        return Take();
    }

    /// Encodes what's left, padded with silence, plus one more frame for the filterbank's delay.
    public byte[] Finish()
    {
        int missing = (1152 - pending[0].Count % 1152) % 1152 + 1152;
        for (int c = 0; c < Channels; c++) pending[c].AddRange(Enumerable.Repeat(0f, missing));
        while (pending[0].Count >= 1152) Frame();
        return Take();
    }

    byte[] Take()
    {
        var d = output.ToArray();
        output.SetLength(0);
        return d;
    }

    // MARK: Frames

    sealed class Granule
    {
        public int[] Ix = new int[576];
        public bool[] Negative = new bool[576];
        public int Bits, BigValues, GlobalGain = 210, Count1;
        public int[] Tables = { 0, 0, 0 };
        public int Region0, Region1;
        public bool QuadB;
    }

    const double MidSideThreshold = 0.5;

    void Frame()
    {
        // 1152 samples per frame: 144 × bitrate / sample rate bytes, one byte more now and then at 44.1 kHz.
        int num = 144 * Bitrate * 1000;
        int bytes = num / SampleRate;
        padRemainder += num % SampleRate;
        int padding = 0;
        if (padRemainder >= SampleRate) { padRemainder -= SampleRate; padding = 1; bytes++; }
        int sideBytes = Channels == 2 ? 32 : 17;
        int mainBits = (bytes - 4 - sideBytes) * 8;

        var spectra = new double[2][][];
        for (int g = 0; g < 2; g++)
        {
            spectra[g] = new double[Channels][];
            for (int c = 0; c < Channels; c++)
                spectra[g][c] = state[c].Granule(pending[c].GetRange(g * 576, 576));
        }
        for (int c = 0; c < Channels; c++) pending[c].RemoveRange(0, 1152);
        // Mid/side when the two channels are much alike (game audio often is): the side channel then costs
        // almost nothing, leaving the bits for the mid.
        bool midSide = false;
        if (Channels == 2)
        {
            double mid = 0, side = 0;
            for (int g = 0; g < 2; g++)
                for (int i = 0; i < cutoff; i++)
                {
                    double l = spectra[g][0][i], r = spectra[g][1][i];
                    mid += (l + r) * (l + r); side += (l - r) * (l - r);
                }
            midSide = side < mid * MidSideThreshold;
            if (midSide)
            {
                double k = 1 / Math.Sqrt(2);
                for (int g = 0; g < 2; g++)
                    for (int i = 0; i < 576; i++)
                    {
                        double l = spectra[g][0][i], r = spectra[g][1][i];
                        spectra[g][0][i] = (l + r) * k; spectra[g][1][i] = (l - r) * k;
                    }
            }
        }
        // One step size for the whole frame, the finest whose bits fit: quantization noise ends up even across
        // both granules and channels, so loud parts get the bits they need.
        var parts = spectra.SelectMany(g => g).ToArray();
        int lo = 0, hi = 255;
        var best = parts.Select(_ => new Granule()).ToArray();
        while (lo <= hi)
        {
            int gain = (lo + hi) / 2;
            if (Quantize(parts, gain, mainBits) is { } trial) { best = trial; hi = gain - 1; }
            else lo = gain + 1;
        }
        Granule At(int g, int c) => best[g * Channels + c];

        var w = new BitWriter();
        // Header: sync, MPEG-1, Layer III, no CRC.
        w.Put(0x7FF, 11); w.Put(3, 2); w.Put(1, 2); w.Put(1, 1);
        w.Put(bitrateIndex, 4); w.Put(rateIndex, 2); w.Put(padding, 1); w.Put(0, 1);
        w.Put(Channels == 2 ? (midSide ? 1 : 0) : 3, 2); w.Put(midSide ? 2 : 0, 2); w.Put(0, 1); w.Put(1, 1); w.Put(0, 2);
        // Side info.
        w.Put(0, 9); // main_data_begin: no bit reservoir
        w.Put(0, Channels == 2 ? 3 : 5);
        for (int c = 0; c < Channels; c++) w.Put(0, 4); // scfsi
        for (int g = 0; g < 2; g++)
            for (int c = 0; c < Channels; c++)
            {
                var gr = At(g, c);
                w.Put(gr.Bits, 12); w.Put(gr.BigValues, 9); w.Put(gr.GlobalGain, 8);
                w.Put(0, 4); // scalefac_compress: no scale factors
                w.Put(0, 1); // window_switching_flag: long blocks
                foreach (var t in gr.Tables) w.Put(t, 5);
                w.Put(gr.Region0, 4); w.Put(gr.Region1, 3);
                w.Put(0, 1); w.Put(0, 1); // preflag, scalefac_scale
                w.Put(gr.QuadB ? 1 : 0, 1);
            }
        for (int g = 0; g < 2; g++)
            for (int c = 0; c < Channels; c++) Write(At(g, c), w);
        int total = bytes * 8;
        System.Diagnostics.Debug.Assert(w.Count <= total, "MP3 frame overflow");
        w.Zeros(total - w.Count); // the rest is ancillary data
        var frame = w.ToArray();
        output.Write(frame, 0, frame.Length);
    }

    // MARK: Filterbank

    sealed class Channel
    {
        /// The polyphase filter's input, newest first.
        readonly double[] x = new double[512];
        /// The previous granule's subband samples, for the MDCT's overlap.
        double[][] previous = Enumerable.Range(0, 32).Select(_ => new double[18]).ToArray();

        static readonly double[] AnalysisWindow = MakeWindow();

        /// The prototype h (512 taps, symmetric) from the table; Layer III's analysis window C is h with its sign
        /// flipped on every other block of 64, scaled so a full-scale input decodes back to full scale.
        static double[] MakeWindow()
        {
            var c = new double[512];
            for (int i = 0; i < 512; i++)
            {
                double h = (i <= 256 ? MP3Tables.Window[i] : MP3Tables.Window[512 - i]) / 65536.0;
                c[i] = ((i / 64) % 2 == 1 ? -h : h) / 32;
            }
            return c;
        }

        static readonly double[][] Matrix = Enumerable.Range(0, 32)
            .Select(k => Enumerable.Range(0, 64).Select(i => Math.Cos((2 * k + 1) * (i - 16) * Math.PI / 64)).ToArray()).ToArray();
        static readonly double[] MdctWindow = Enumerable.Range(0, 36).Select(i => Math.Sin(Math.PI / 36 * (i + 0.5))).ToArray();
        static readonly double[][] MdctCos = Enumerable.Range(0, 18)
            .Select(m => Enumerable.Range(0, 36).Select(i => Math.Cos(Math.PI / 72 * (2 * i + 19) * (2 * m + 1))).ToArray()).ToArray();
        static readonly (double Cs, double Ca)[] Alias = new[] { -0.6, -0.535, -0.33, -0.185, -0.095, -0.041, -0.0142, -0.0037 }
            .Select(c => { double s = Math.Sqrt(1 + c * c); return (1 / s, c / s); }).ToArray();

        /// 576 samples → 576 frequency lines.
        public double[] Granule(List<float> input)
        {
            var sub = Enumerable.Range(0, 32).Select(_ => new double[18]).ToArray(); // [band][time]
            var y = new double[64];
            var c = AnalysisWindow;
            for (int t = 0; t < 18; t++)
            {
                for (int i = 511; i >= 32; i--) x[i] = x[i - 32];
                for (int i = 0; i < 32; i++) x[31 - i] = input[t * 32 + i];
                for (int i = 0; i < 64; i++)
                {
                    double s = 0;
                    for (int j = 0; j < 8; j++) s += c[i + 64 * j] * x[i + 64 * j];
                    y[i] = s;
                }
                for (int k = 0; k < 32; k++)
                {
                    var m = Matrix[k];
                    double s = 0;
                    for (int i = 0; i < 64; i++) s += m[i] * y[i];
                    // Every other sample of the odd bands is inverted, as the format expects.
                    sub[k][t] = k % 2 == 1 && t % 2 == 1 ? -s : s;
                }
            }
            var xr = new double[576];
            var z = new double[36];
            for (int k = 0; k < 32; k++)
            {
                for (int i = 0; i < 18; i++) { z[i] = previous[k][i] * MdctWindow[i]; z[i + 18] = sub[k][i] * MdctWindow[i + 18]; }
                for (int m = 0; m < 18; m++)
                {
                    var row = MdctCos[m];
                    double s = 0;
                    for (int i = 0; i < 36; i++) s += z[i] * row[i];
                    xr[k * 18 + m] = s / 9; // the decoder's inverse transform doesn't divide, so this does
                }
            }
            previous = sub;
            // Alias reduction between neighbouring bands (the decoder undoes it).
            for (int k = 1; k < 32; k++)
                for (int i = 0; i < 8; i++)
                {
                    double a = xr[k * 18 - 1 - i], b = xr[k * 18 + i];
                    var (cs, ca) = Alias[i];
                    xr[k * 18 - 1 - i] = a * cs + b * ca;
                    xr[k * 18 + i] = b * cs - a * ca;
                }
            return xr;
        }
    }

    // MARK: Quantizing and coding

    /// Every part quantized at `gain`, or null if they don't fit in `budget` bits (or one part in its 4095).
    Granule[]? Quantize(double[][] parts, int gain, int budget)
    {
        var result = new Granule[parts.Length];
        int total = 0;
        for (int p = 0; p < parts.Length; p++)
        {
            var xr = parts[p];
            double peak = 0;
            for (int i = 0; i < cutoff; i++) peak = Math.Max(peak, Math.Abs(xr[i]));
            if (peak < 1e-9) { result[p] = new Granule(); continue; } // silence: no bits at all
            var g = Quantized(xr, gain);
            if (g == null || !Layout(g)) return null;
            for (int i = 0; i < cutoff; i++) if (xr[i] < 0) g.Negative[i] = true;
            total += g.Bits;
            if (total > budget) return null;
            result[p] = g;
        }
        return result;
    }

    Granule? Quantized(double[] xr, int gain)
    {
        var g = new Granule { GlobalGain = gain };
        double step = Math.Pow(2, -(gain - 210) / 4.0);
        for (int i = 0; i < cutoff; i++)
        {
            int v = (int)(Math.Pow(Math.Abs(xr[i]) * step, 0.75) + 0.4054);
            if (v > 8191 + 15) return null;
            g.Ix[i] = v;
        }
        return g;
    }

    /// Splits the spectrum into big values, count1 and zeros, picks regions and tables, and counts the bits.
    /// False if it can't be coded.
    bool Layout(Granule g)
    {
        var ix = g.Ix;
        int i = 576;
        while (i > 1 && ix[i - 1] == 0 && ix[i - 2] == 0) i -= 2;
        int count1 = 0;
        while (i > 3 && ix[i - 1] <= 1 && ix[i - 2] <= 1 && ix[i - 3] <= 1 && ix[i - 4] <= 1) { count1++; i -= 4; }
        g.BigValues = i / 2;
        g.Count1 = count1;
        int end = i;

        // Count1 bits for both tables.
        int bitsA = 0, bitsB = 0;
        for (int q = 0; q < count1; q++)
        {
            int o = end + q * 4;
            int idx = ix[o] * 8 + ix[o + 1] * 4 + ix[o + 2] * 2 + ix[o + 3];
            int signs = ix[o] + ix[o + 1] + ix[o + 2] + ix[o + 3];
            bitsA += MP3Tables.QuadALens[idx] + signs;
            bitsB += 4 + signs;
        }
        g.QuadB = bitsB < bitsA;

        // Big values: the cost of each band (cut off at `end`) for each table, then the best split into 3 regions
        // (region boundaries are always band edges).
        var edges = sfb.Select(e => Math.Min(e, end)).ToArray();
        edges[22] = end;
        var bandPeak = new int[22];
        var bandCost = new int[22, 32];
        for (int b = 0; b < 22; b++)
        {
            if (edges[b + 1] <= edges[b]) continue;
            int peak = 0;
            for (int k = edges[b]; k < edges[b + 1]; k++) peak = Math.Max(peak, ix[k]);
            bandPeak[b] = peak;
            foreach (var t in AllTables)
                if (Fits(t, peak)) bandCost[b, t] = PairBits(ix, edges[b], edges[b + 1], t);
        }
        (int Table, int Bits) Cost(int b0, int b1)
        {
            int peak = 0;
            for (int b = b0; b < b1; b++) peak = Math.Max(peak, bandPeak[b]);
            if (peak == 0) return (0, 0);
            var best = (Table: 0, Bits: int.MaxValue);
            foreach (var t in Candidates(peak))
            {
                int bits = 0;
                for (int b = b0; b < b1; b++) bits += bandCost[b, t];
                if (bits < best.Bits) best = (t, bits);
            }
            return best;
        }
        int bestBits = int.MaxValue, bestR0 = 0, bestR1 = 0;
        int[] bestTables = { 0, 0, 0 };
        for (int r0 = 0; r0 <= 15; r0++)
        {
            int a = Math.Min(r0 + 1, 22);
            var c0 = Cost(0, a);
            if (c0.Bits >= bestBits) continue;
            for (int r1 = 0; r1 <= 7 && r0 + r1 + 2 <= 22; r1++)
            {
                int b = r0 + r1 + 2;
                var c1 = Cost(a, b);
                var c2 = Cost(b, 22);
                long total = (long)c0.Bits + c1.Bits + c2.Bits;
                if (total < bestBits)
                {
                    bestBits = (int)total;
                    bestR0 = r0; bestR1 = r1;
                    bestTables = new[] { c0.Table, c1.Table, c2.Table };
                }
                if (edges[b] >= end) break;
            }
            if (edges[a] >= end) break;
        }
        if (bestBits == int.MaxValue) return false;
        g.Region0 = bestR0; g.Region1 = bestR1; g.Tables = bestTables;
        g.Bits = bestBits + (g.QuadB ? bitsB : bitsA);
        return g.Bits < 4096;
    }

    static readonly int[] AllTables = new[] { 1, 2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15 }.Concat(Enumerable.Range(16, 16)).ToArray();

    static readonly Dictionary<int, int> Linbits = new()
    {
        [16] = 1, [17] = 2, [18] = 3, [19] = 4, [20] = 6, [21] = 8, [22] = 10, [23] = 13,
        [24] = 4, [25] = 5, [26] = 6, [27] = 7, [28] = 8, [29] = 9, [30] = 11, [31] = 13,
    };

    static bool Fits(int table, int peak) =>
        table >= 16 ? peak < 15 || (1 << Linbits[table]) - 1 >= peak - 15 : peak < Codes(table).Size;

    /// Tables that can code values up to `peak`.
    static int[] Candidates(int peak)
    {
        switch (peak)
        {
            case 1: return new[] { 1, 2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15 };
            case 2: return new[] { 2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15 };
            case 3: return new[] { 5, 6, 7, 8, 9, 10, 11, 12, 13, 15 };
            case <= 5: return new[] { 7, 8, 9, 10, 11, 12, 13, 15 };
            case <= 7: return new[] { 10, 11, 12, 13, 15 };
            case <= 15: return new[] { 13, 15 };
            default:
                int need = peak - 15;
                var list = new List<int>();
                foreach (var range in new[] { Enumerable.Range(16, 8), Enumerable.Range(24, 8) })
                    foreach (var t in range)
                        if ((1 << Linbits[t]) - 1 >= need) { list.Add(t); break; }
                return list.ToArray();
        }
    }

    static (int Size, uint[] Codes, byte[] Lens, int Linbits) Codes(int table)
    {
        int key = table >= 24 ? 24 : table >= 16 ? 16 : table;
        var t = MP3Tables.Pairs[key];
        return (t.Size, t.Codes, t.Lens, Linbits.TryGetValue(table, out var l) ? l : 0);
    }

    static int PairBits(int[] ix, int from, int to, int table)
    {
        var t = Codes(table);
        int bits = 0;
        for (int i = from; i < to; i += 2)
        {
            int x = ix[i], y = ix[i + 1];
            if (t.Linbits > 0)
            {
                if (x >= 15) { bits += t.Linbits; x = 15; }
                if (y >= 15) { bits += t.Linbits; y = 15; }
            }
            bits += t.Lens[x * t.Size + y] + (x > 0 ? 1 : 0) + (y > 0 ? 1 : 0);
        }
        return bits;
    }

    void Write(Granule g, BitWriter w)
    {
        int start = w.Count;
        int end = g.BigValues * 2;
        var bounds = sfb.Select(e => Math.Min(e, end)).ToArray();
        bounds[22] = end;
        int a = bounds[g.Region0 + 1], b = bounds[g.Region0 + g.Region1 + 2];
        var regions = new[] { (0, a), (a, b), (b, end) };
        for (int r = 0; r < 3; r++)
        {
            var (from, to) = regions[r];
            int table = g.Tables[r];
            if (to <= from || table == 0) continue;
            var t = Codes(table);
            for (int i = from; i < to; i += 2)
            {
                int x = g.Ix[i], y = g.Ix[i + 1];
                int cx = t.Linbits > 0 ? Math.Min(x, 15) : x, cy = t.Linbits > 0 ? Math.Min(y, 15) : y;
                int k = cx * t.Size + cy;
                w.Put((int)t.Codes[k], t.Lens[k]);
                if (t.Linbits > 0 && x >= 15) w.Put(x - 15, t.Linbits);
                if (x > 0) w.Put(g.Negative[i] ? 1 : 0, 1);
                if (t.Linbits > 0 && y >= 15) w.Put(y - 15, t.Linbits);
                if (y > 0) w.Put(g.Negative[i + 1] ? 1 : 0, 1);
            }
        }
        for (int q = 0; q < g.Count1; q++)
        {
            int o = end + q * 4;
            int idx = g.Ix[o] * 8 + g.Ix[o + 1] * 4 + g.Ix[o + 2] * 2 + g.Ix[o + 3];
            if (g.QuadB) w.Put((int)MP3Tables.QuadBCodes[idx], MP3Tables.QuadBLens[idx]);
            else w.Put((int)MP3Tables.QuadACodes[idx], MP3Tables.QuadALens[idx]);
            for (int j = 0; j < 4; j++) if (g.Ix[o + j] > 0) w.Put(g.Negative[o + j] ? 1 : 0, 1);
        }
        System.Diagnostics.Debug.Assert(w.Count - start == g.Bits, "MP3 granule bit count mismatch");
    }

    /// Writes bits most significant first.
    sealed class BitWriter
    {
        readonly List<byte> bytes = new();
        ulong acc;
        int filled;
        public int Count { get; private set; }

        /// `n` up to 32 bits of `value`.
        public void Put(int value, int n)
        {
            if (n <= 0) return;
            acc = (acc << n) | ((ulong)(uint)value & ((1UL << n) - 1));
            filled += n;
            Count += n;
            while (filled >= 8)
            {
                filled -= 8;
                bytes.Add((byte)(acc >> filled));
            }
            acc &= (1UL << filled) - 1;
        }

        public void Zeros(int n)
        {
            while (n > 0) { int k = Math.Min(n, 32); Put(0, k); n -= k; }
        }

        public byte[] ToArray() => bytes.ToArray();
    }
}
