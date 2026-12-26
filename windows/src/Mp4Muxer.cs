using System.Buffers.Binary;
using System.Text;

namespace Rewind;

sealed class Mp4Muxer : IDisposable
{
    public const int VideoTimescale = 90_000;

    sealed class Track
    {
        public required int Id;
        public required bool IsVideo;
        public required int Timescale;
        public CodecConfig? Video;
        public int SampleRate, Channels, Bitrate;
        public byte[]? AudioConfig;
        public long EditMediaTime, DelaySamples;
        public string Name = "";
        public bool Omitted;
        public readonly List<int> Sizes = new();
        public readonly List<long> Offsets = new();
        public readonly List<long> Dts = new();
        public readonly List<int> Sync = new();
        public long LastDuration;
        public long Duration => Dts.Count == 0 ? 0 : Dts[^1] - Dts[0] + LastDuration;
        public long Presentation => Math.Max(Duration - EditMediaTime, 0) + DelaySamples;
    }

    const int MdatHeader = 16;
    readonly string path;
    readonly bool fastStart;
    readonly FileStream? fs;
    readonly List<(Func<int, byte[]> Load, int Index)> planned = new();
    readonly List<Track> tracks = new();
    readonly long mdatStart;
    readonly byte[] ftyp;
    long position;
    bool finished;
    BinaryWriter? journal;

    public Mp4Muxer(string path, bool fastStart)
    {
        this.path = path;
        this.fastStart = fastStart;
        ftyp = BuildFtyp();
        mdatStart = ftyp.Length;
        position = mdatStart + MdatHeader;
        if (fastStart) return;
        var index = new FileStream(path + JournalSuffix, FileMode.Create, FileAccess.Write, FileShare.None);
        try { fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 20); }
        catch { index.Dispose(); File.Delete(path + JournalSuffix); throw; }
        journal = new BinaryWriter(index);
        try { File.SetAttributes(path + JournalSuffix, FileAttributes.Hidden); } catch { } // some drives have no hidden files
        fs.Write(ftyp);
        fs.Write(MdatHeaderBytes(0));
    }

    /// For Recover: carries on with a file that's already there.
    Mp4Muxer(string path, FileStream existing)
    {
        this.path = path;
        ftyp = BuildFtyp();
        mdatStart = ftyp.Length;
        position = mdatStart + MdatHeader;
        fs = existing;
    }

    // MARK: Recovering a recording that was cut off

    /// An MP4 can't be opened without the list of its samples, which goes in at the very end. While recording, that
    /// list is also kept in a small file beside the recording, so a crash or a full drive doesn't cost the recording.
    public const string JournalSuffix = ".rewind-index";

    /// Makes sure what's recorded so far is on the drive. The samples go first, so the list isn't ahead of them.
    public void Flush()
    {
        fs!.Flush(true);
        journal!.Flush();
        ((FileStream)journal.BaseStream).Flush(true);
    }

    /// Lets go of an unfinished file without deleting it, for Recover.
    public void Keep()
    {
        finished = true;
        try { fs?.Dispose(); } catch { } // on a full drive, the last buffered bytes don't fit
        try { journal?.Dispose(); } catch { }
    }

    /// Finishes a recording that was cut off, from the list beside it. Returns its length: 0 when it had no video
    /// yet (it's removed). Throws, leaving both files as they were, when it can't be finished now.
    public static double Recover(string path)
    {
        var index = path + JournalSuffix;
        if (!File.Exists(path)) return 0; // moved or in the Recycle Bin: the index stays in case it comes back
        // Finished after all (only its index was left behind), or replaced since: the index must not touch it.
        double seconds = 0;
        try { seconds = Mp4Reader.Open(path).Video?.PresentedDuration ?? 0; } catch { }
        if (seconds > 0) { File.Delete(index); return seconds; }
        // Opened first and for itself: a recording still in progress holds this one.
        using (var list = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
            var m = new Mp4Muxer(path, file);
            m.ReadJournal(new BinaryReader(list), file.Length);
            seconds = m.VideoSeconds;
            // Not an empty recording: its index is damaged. Never thrown away by itself.
            if (seconds <= 0 && file.Length > 1_000_000) throw new RewindException("The recording's index is damaged.");
            if (seconds > 0)
            {
                file.SetLength(m.position);
                m.Finish();
            }
        }
        if (seconds <= 0) File.Delete(path);
        File.Delete(index);
        return seconds;
    }

    void JournalTrack(Track t)
    {
        if (this.journal is not { } journal) return;
        void Bytes(byte[]? b) { journal.Write(b?.Length ?? -1); if (b != null) journal.Write(b); }
        journal.Write((byte)'T');
        journal.Write(t.IsVideo);
        if (t.Video is { } v)
        {
            journal.Write((int)v.Codec); journal.Write(v.Width); journal.Write(v.Height); journal.Write(v.Fps);
            Bytes(v.Vps); Bytes(v.Sps); Bytes(v.Pps); Bytes(v.SequenceHeader);
            journal.Write(t.EditMediaTime);
        }
        else
        {
            journal.Write(t.SampleRate); journal.Write(t.Channels); journal.Write(t.Bitrate);
            Bytes(t.AudioConfig);
            journal.Write(t.EditMediaTime); journal.Write(t.DelaySamples); journal.Write(t.Name);
        }
    }

    /// Up to the first sample that isn't wholly in the file, or where the list itself was cut off.
    void ReadJournal(BinaryReader r, long fileLength)
    {
        byte[]? Bytes() { int n = r.ReadInt32(); return n < 0 ? null : r.ReadBytes(n); }
        try
        {
            while (true)
            {
                switch (r.ReadByte())
                {
                    case (byte)'T':
                        if (r.ReadBoolean())
                        {
                            var config = new CodecConfig
                            {
                                Codec = (VideoCodec)r.ReadInt32(), Width = r.ReadInt32(), Height = r.ReadInt32(), Fps = r.ReadInt32(),
                                Vps = Bytes(), Sps = Bytes(), Pps = Bytes(), SequenceHeader = Bytes(),
                            };
                            AddVideo(config, r.ReadInt64());
                        }
                        else AddAudio(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), Bytes() ?? Array.Empty<byte>(), r.ReadInt64(), r.ReadInt64(), r.ReadString());
                        break;
                    case (byte)'S':
                        int track = r.ReadByte(), size = r.ReadInt32();
                        long dts = r.ReadInt64();
                        bool sync = r.ReadBoolean();
                        if (track >= tracks.Count || size < 0 || position + size > fileLength) return;
                        AddSample(track, size, dts, sync);
                        position += size;
                        break;
                    default: return;
                }
            }
        }
        catch (EndOfStreamException) { }
    }

    static byte[] MdatHeaderBytes(long size)
    {
        var hdr = new byte[MdatHeader];
        BinaryPrimitives.WriteUInt32BigEndian(hdr, 1);
        Encoding.ASCII.GetBytes("mdat", hdr.AsSpan(4));
        BinaryPrimitives.WriteUInt64BigEndian(hdr.AsSpan(8), (ulong)size);
        return hdr;
    }

    public int AddVideo(CodecConfig cfg, long editMediaTime = 0)
    {
        var t = new Track
        {
            Id = tracks.Count + 1, IsVideo = true, Timescale = VideoTimescale, Video = cfg,
            LastDuration = VideoTimescale / Math.Max(cfg.Fps, 1), EditMediaTime = editMediaTime,
        };
        tracks.Add(t);
        JournalTrack(t);
        return tracks.Count - 1;
    }

    /// `name` is what players list the track as ("Discord", "Mic").
    public int AddAudio(int sampleRate, int channels, int bitrate, byte[] audioSpecificConfig, long editMediaTime = 0, long delaySamples = 0,
                        string name = "")
    {
        var t = new Track
        {
            Id = tracks.Count + 1, IsVideo = false, Timescale = sampleRate, SampleRate = sampleRate, Channels = channels,
            Bitrate = bitrate, AudioConfig = audioSpecificConfig, LastDuration = 1024,
            EditMediaTime = editMediaTime, DelaySamples = delaySamples, Name = name,
        };
        tracks.Add(t);
        JournalTrack(t);
        return tracks.Count - 1;
    }

    public void Write(int track, ReadOnlyMemory<byte> data, long dts, bool sync)
    {
        if (fastStart) { Write(track, data.Length, dts, sync, data.ToArray); return; }
        AddSample(track, data.Length, dts, sync);
        fs!.Write(data.Span);
        position += data.Length;
        journal!.Write((byte)'S');
        journal.Write((byte)track);
        journal.Write(data.Length);
        journal.Write(dts);
        journal.Write(sync);
    }

    /// Clips only: a sample whose bytes are read when the file is written (e.g. from the clip being trimmed).
    public void Write(int track, int size, long dts, bool sync, Func<byte[]> load) => Write(track, size, dts, sync, _ => load(), 0);

    /// The same, with one function for many samples: an hour of footage has a million of them.
    public void Write(int track, int size, long dts, bool sync, Func<int, byte[]> load, int index)
    {
        AddSample(track, size, dts, sync);
        planned.Add((load, index));
        position += size;
    }

    void AddSample(int track, int size, long dts, bool sync)
    {
        var t = tracks[track];
        if (t.Dts.Count > 0 && dts <= t.Dts[^1]) dts = t.Dts[^1] + 1;
        t.Offsets.Add(position);
        t.Sizes.Add(size);
        t.Dts.Add(dts);
        if (sync) t.Sync.Add(t.Dts.Count);
    }

    public int SampleCount(int track) => tracks[track].Dts.Count;

    /// Leaves a track out of the file (its samples stay behind as unused bytes).
    public void Omit(int track) => tracks[track].Omitted = true;

    public double VideoSeconds => tracks.FirstOrDefault(t => t.IsVideo) is { } v ? v.Duration / (double)v.Timescale : 0;

    public void Finish()
    {
        if (finished) return;
        finished = true;
        long mdatSize = position - mdatStart;

        if (!fastStart)
        {
            fs!.Position = mdatStart;
            fs.Write(MdatHeaderBytes(mdatSize));
            fs.Position = position;
            fs.Write(BuildMoov(0));
            fs.Flush(true);
            fs.Dispose();
            if (journal == null) return;
            try { journal.Dispose(); File.Delete(path + JournalSuffix); }
            catch (Exception e) { Log.Error("recording index", e); } // the recording itself is finished
            return;
        }

        // ftyp, moov, mdat: every sample offset moves forward by the size of moov.
        var moov = BuildMoov(0);
        moov = BuildMoov(moov.Length);
        moov = BuildMoov(moov.Length); // in case co64 changed the size
        var part = path + ".part";
        try
        {
            using (var outFs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                outFs.SetLength(ftyp.Length + moov.Length + mdatSize);
                outFs.Write(ftyp);
                outFs.Write(moov);
                outFs.Write(MdatHeaderBytes(mdatSize));
                foreach (var (load, index) in planned) outFs.Write(load(index));
            }
            File.Move(part, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(part); } catch { }
            throw;
        }
        finally { planned.Clear(); }
    }

    public void Abort()
    {
        finished = true;
        planned.Clear();
        if (fs == null) return;
        Keep();
        try { File.Delete(path); } catch { }
        try { File.Delete(path + JournalSuffix); } catch { }
    }

    public void Dispose()
    {
        if (!finished) Abort();
    }


    static byte[] BuildFtyp()
    {
        var b = new Box();
        b.Begin("ftyp").Fourcc("isom").U32(0x200).Fourcc("isom").Fourcc("iso2").Fourcc("avc1").Fourcc("mp41").End();
        return b.ToArray();
    }

    static uint MacTime() => (uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 2082844800L);

    byte[] BuildMoov(long shift)
    {
        uint now = MacTime();
        var b = new Box();
        var kept = tracks.Where(t => !t.Omitted).ToList();
        long movieDuration = kept.Count == 0 ? 0 : kept.Max(t => t.Presentation * 1000 / t.Timescale);
        var firstAudio = kept.FirstOrDefault(t => !t.IsVideo);
        b.Begin("moov");
        b.Full("mvhd", 0, 0).U32(now).U32(now).U32(1000).U32((uint)movieDuration)
            .U32(0x00010000).U16(0x0100).Zeros(10).Matrix().Zeros(24).U32((uint)(tracks.Count + 1)).End();
        // Only the first sound track plays by default; the rest are alternatives (one group), so players that
        // play every enabled track don't play the same sound several times over.
        foreach (var t in kept) BuildTrak(b, t, now, shift, enabled: t.IsVideo || t == firstAudio);
        b.End();
        return b.ToArray();
    }

    void BuildTrak(Box b, Track t, uint now, long shift, bool enabled)
    {
        long dur = t.Duration;
        long movieDur = t.Presentation * 1000 / t.Timescale;
        int w = t.Video?.Width ?? 0, h = t.Video?.Height ?? 0;
        b.Begin("trak");
        b.Full("tkhd", 0, enabled ? 3u : 2u).U32(now).U32(now).U32((uint)t.Id).U32(0).U32((uint)movieDur).Zeros(8)
            .U16(0).U16(t.IsVideo ? (ushort)0 : (ushort)1).U16(t.IsVideo ? (ushort)0 : (ushort)0x0100).U16(0).Matrix()
            .U32((uint)w << 16).U32((uint)h << 16).End();
        if (t.EditMediaTime > 0 || t.DelaySamples > 0)
        {
            long delayMovie = t.DelaySamples * 1000 / t.Timescale;
            b.Begin("edts").Full("elst", 0, 0).U32(t.DelaySamples > 0 ? 2u : 1u);
            if (t.DelaySamples > 0) b.U32((uint)delayMovie).U32(0xFFFFFFFF).U16(1).U16(0); // empty edit: nothing yet
            b.U32((uint)Math.Max(movieDur - delayMovie, 0)).U32((uint)t.EditMediaTime).U16(1).U16(0);
            b.End().End();
        }
        b.Begin("mdia");
        if (dur > uint.MaxValue)
            b.Full("mdhd", 1, 0).U64(now).U64(now).U32((uint)t.Timescale).U64((ulong)dur).U16(0x55C4).U16(0).End();
        else
            b.Full("mdhd", 0, 0).U32(now).U32(now).U32((uint)t.Timescale).U32((uint)dur).U16(0x55C4).U16(0).End();
        b.Full("hdlr", 0, 0).U32(0).Fourcc(t.IsVideo ? "vide" : "soun").Zeros(12)
            .Bytes(Encoding.UTF8.GetBytes((t.IsVideo ? "VideoHandler" : t.Name.Length > 0 ? t.Name : "SoundHandler") + "\0")).End();
        b.Begin("minf");
        if (t.IsVideo) b.Full("vmhd", 0, 1).U16(0).U16(0).U16(0).U16(0).End();
        else b.Full("smhd", 0, 0).U16(0).U16(0).End();
        b.Begin("dinf").Full("dref", 0, 0).U32(1).Full("url ", 0, 1).End().End().End();
        b.Begin("stbl");
        b.Full("stsd", 0, 0).U32(1);
        if (t.IsVideo) VideoEntry(b, t.Video!); else AudioEntry(b, t);
        b.End();

        var runs = new List<(uint count, uint delta)>();
        for (int i = 0; i < t.Dts.Count; i++)
        {
            long d = i + 1 < t.Dts.Count ? t.Dts[i + 1] - t.Dts[i] : t.LastDuration;
            uint delta = (uint)Math.Clamp(d, 1, uint.MaxValue);
            if (runs.Count > 0 && runs[^1].delta == delta) runs[^1] = (runs[^1].count + 1, delta);
            else runs.Add((1, delta));
        }
        b.Full("stts", 0, 0).U32((uint)runs.Count);
        foreach (var (count, delta) in runs) b.U32(count).U32(delta);
        b.End();

        if (t.IsVideo && t.Sync.Count < t.Dts.Count)
        {
            b.Full("stss", 0, 0).U32((uint)t.Sync.Count);
            foreach (var s in t.Sync) b.U32((uint)s);
            b.End();
        }

        b.Full("stsc", 0, 0).U32(1).U32(1).U32(1).U32(1).End();
        b.Full("stsz", 0, 0).U32(0).U32((uint)t.Sizes.Count);
        foreach (var s in t.Sizes) b.U32((uint)s);
        b.End();

        bool large = t.Offsets.Count > 0 && t.Offsets[^1] + shift > uint.MaxValue;
        b.Full(large ? "co64" : "stco", 0, 0).U32((uint)t.Offsets.Count);
        foreach (var o in t.Offsets) { if (large) b.U64((ulong)(o + shift)); else b.U32((uint)(o + shift)); }
        b.End();

        b.End();
        b.End();
        b.End();
        b.End();
    }

    static void VideoEntry(Box b, CodecConfig c)
    {
        var (entry, coding) = c.Codec switch
        {
            VideoCodec.Hevc => ("hvc1", "HEVC Coding"),
            VideoCodec.Av1 => ("av01", "AOM Coding"),
            _ => ("avc1", "AVC Coding"),
        };
        b.Begin(entry).Zeros(6).U16(1)
            .U16(0).U16(0).Zeros(12)
            .U16((ushort)c.Width).U16((ushort)c.Height)
            .U32(0x00480000).U32(0x00480000).U32(0).U16(1);
        var name = new byte[32];
        var label = Encoding.ASCII.GetBytes(coding);
        name[0] = (byte)label.Length;
        label.CopyTo(name, 1);
        b.Bytes(name).U16(0x0018).U16(0xFFFF);
        if (c.Codec == VideoCodec.Hevc) Hvcc(b, c);
        else if (c.Codec == VideoCodec.Av1) b.Begin("av1C").Bytes(Av1.ConfigRecord(c.SequenceHeader!)).End();
        else Avcc(b, c);
        b.Begin("colr").Fourcc("nclx").U16(1).U16(1).U16(1).U8(0).End();
        b.Begin("pasp").U32(1).U32(1).End();
        b.End();
    }

    static void Avcc(Box b, CodecConfig c)
    {
        var sps = c.Sps!; var pps = c.Pps!;
        b.Begin("avcC").U8(1).U8(sps[1]).U8(sps[2]).U8(sps[3]).U8(0xFF)
            .U8(0xE1).U16((ushort)sps.Length).Bytes(sps)
            .U8(1).U16((ushort)pps.Length).Bytes(pps);
        if (sps[1] is 100 or 110 or 122 or 144)
            b.U8(0xFC | 1).U8(0xF8).U8(0xF8).U8(0);
        b.End();
    }

    static void Hvcc(Box b, CodecConfig c)
    {
        var r = Nal.Unescape(c.Sps!);
        int maxSubLayers = ((r[2] >> 1) & 7) + 1;
        int nested = r[2] & 1;
        b.Begin("hvcC").U8(1)
            .U8(r[3])                         // general_profile_space / tier / profile_idc
            .Bytes(r.AsSpan(4, 4))            // general_profile_compatibility_flags
            .Bytes(r.AsSpan(8, 6))            // general_constraint_indicator_flags
            .U8(r[14])                        // general_level_idc
            .U16(0xF000).U8(0xFC).U8(0xFC | 1).U8(0xF8).U8(0xF8)
            .U16(0)
            .U8((byte)((maxSubLayers << 3) | (nested << 2) | 3))
            .U8(3);
        foreach (var (type, nal) in new[] { (32, c.Vps!), (33, c.Sps!), (34, c.Pps!) })
            b.U8((byte)(0x80 | type)).U16(1).U16((ushort)nal.Length).Bytes(nal);
        b.End();
    }

    static void AudioEntry(Box b, Track t)
    {
        var asc = t.AudioConfig!;
        b.Begin("mp4a").Zeros(6).U16(1).Zeros(8)
            .U16((ushort)t.Channels).U16(16).U16(0).U16(0).U32((uint)t.SampleRate << 16);
        int decSpecific = 2 + asc.Length;
        int decConfig = 13 + decSpecific;
        int esLen = 3 + 2 + decConfig + 3;
        b.Full("esds", 0, 0)
            .U8(0x03).U8((byte)esLen).U16((ushort)t.Id).U8(0)
            .U8(0x04).U8((byte)decConfig).U8(0x40).U8(0x15).U24(0).U32((uint)t.Bitrate).U32((uint)t.Bitrate)
            .U8(0x05).U8((byte)asc.Length).Bytes(asc)
            .U8(0x06).U8(1).U8(0x02)
            .End();
        b.End();
    }

    sealed class Box
    {
        readonly MemoryStream ms = new();
        readonly Stack<long> starts = new();

        public Box Begin(string type) { starts.Push(ms.Position); U32(0); return Fourcc(type); }
        public Box Full(string type, byte version, uint flags) { Begin(type); return U32(((uint)version << 24) | flags); }

        public Box End()
        {
            long s = starts.Pop(), e = ms.Position;
            ms.Position = s;
            U32((uint)(e - s));
            ms.Position = e;
            return this;
        }

        public Box U8(byte v) { ms.WriteByte(v); return this; }
        public Box U16(ushort v) { Span<byte> x = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(x, v); ms.Write(x); return this; }
        public Box U24(uint v) { U8((byte)(v >> 16)); U8((byte)(v >> 8)); return U8((byte)v); }
        public Box U32(uint v) { Span<byte> x = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(x, v); ms.Write(x); return this; }
        public Box U64(ulong v) { Span<byte> x = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(x, v); ms.Write(x); return this; }
        public Box Bytes(ReadOnlySpan<byte> v) { ms.Write(v); return this; }
        public Box Zeros(int n) { for (int i = 0; i < n; i++) ms.WriteByte(0); return this; }
        public Box Fourcc(string s) { ms.Write(Encoding.ASCII.GetBytes(s)); return this; }
        public Box Matrix() => U32(0x00010000).U32(0).U32(0).U32(0).U32(0x00010000).U32(0).U32(0).U32(0).U32(0x40000000);
        public byte[] ToArray() => ms.ToArray();
    }
}
