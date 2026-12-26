namespace Rewind;

/// A sound track's place in a stretch of footage. `App`: an app's own track. `Copy`: the plain game sound that's only
/// needed when no app has a track (SoundNames.IsPlainCopy). `Heard`: it made sound in this part.
sealed record SoundInfo(long Origin, string Name, bool App, bool Copy, bool Heard);

/// Footage a clip can be written from. The lists say what there is; the bytes are fetched one sample at a time.
sealed record FootagePart(IReadOnlyList<(long Pts, int Size, bool IsKey)> Video, Func<int, byte[]> LoadVideo,
    IReadOnlyList<(SoundInfo Info, IReadOnlyList<(long Index, int Size)> Packets, Func<int, byte[]> Load)> Sounds)
{
    public static FootagePart Of(IReadOnlyList<EncodedFrame> video, IReadOnlyList<AudioPackets> audio) => new(
        video.Select(f => (f.Pts, f.Size, f.IsKey)).ToArray(), i => video[i].Data.ToArray(),
        audio.Select(a => (a.Info, (IReadOnlyList<(long, int)>)a.Packets.Select(p => (p.Index, p.Data.Length)).ToArray(), (Func<int, byte[]>)(i => a.Packets[i].Data))).ToArray());
}

/// About ten seconds of a long replay, starting at a keyframe. It's cut from the buffer in memory and then written to
/// the drive. Counted references: the file goes when the last one does, so a clip being saved can still read a chunk the
/// buffer has already let go of. Windows itself removes the file if Rewind dies.
sealed class ReplayChunk
{
    public long Start { get; }
    /// The time of the keyframe that follows. A chunk that starts exactly there carries on from this one.
    public long End { get; }
    /// When its keyframes are: a clip can start at any of them.
    public long[] Keys { get; }
    public CodecConfig Config { get; }
    /// The game it's from ("" when everything on screen is kept).
    public string Game { get; }
    public long Bytes { get; }

    readonly object gate = new();
    readonly SoundInfo[] sounds;
    IReadOnlyList<EncodedFrame>? video;
    IReadOnlyList<AudioPackets>? audio;
    FileStream? file;
    long indexAt;
    int references = 1;
    /// Somebody is reading the copy in memory.
    bool lent;

    public ReplayChunk(IReadOnlyList<EncodedFrame> video, IReadOnlyList<AudioPackets> audio, long end, string game)
    {
        this.video = video;
        this.audio = audio;
        foreach (var f in video) f.Block?.Acquire();
        sounds = audio.Select(a => a.Info).ToArray();
        Start = video[0].Pts;
        End = end;
        Keys = video.Where(f => f.IsKey).Select(f => f.Pts).ToArray();
        Config = video[0].Config;
        Game = game;
        Bytes = video.Sum(f => (long)f.Size) + audio.Sum(a => a.Packets.Sum(p => (long)p.Data.Length));
    }

    public bool OnDrive { get { lock (gate) return file != null; } }

    public void Acquire() => Interlocked.Increment(ref references);

    public void Release()
    {
        if (Interlocked.Decrement(ref references) > 0) return;
        lock (gate)
        {
            file?.Dispose();
            foreach (var f in video ?? []) f.Block?.Release();
            video = null;
            audio = null;
        }
    }

    /// Writes it to `folder` and lets go of the copy in memory. Stays in memory if that fails.
    public void WriteTo(string folder)
    {
        IReadOnlyList<EncodedFrame>? video;
        IReadOnlyList<AudioPackets>? audio;
        lock (gate) { video = this.video; audio = this.audio; }
        if (video == null || audio == null) return;
        Directory.CreateDirectory(folder);
        // Everything on screen is in here: nobody else can open it, and it's gone as soon as it's closed.
        var stream = new FileStream(Path.Combine(folder, Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            1 << 20, FileOptions.DeleteOnClose);
        try
        {
            foreach (var f in video) stream.Write(f.Data.Span);
            foreach (var a in audio) foreach (var (_, data) in a.Packets) stream.Write(data);
            long at = stream.Position;
            var w = new BinaryWriter(stream);
            w.Write(video.Count);
            foreach (var f in video) { w.Write(f.Pts); w.Write(f.Size); w.Write(f.IsKey); }
            foreach (var a in audio)
            {
                w.Write(a.Packets.Count);
                foreach (var (index, data) in a.Packets) { w.Write(index); w.Write(data.Length); }
            }
            w.Flush();
            stream.Flush();
            lock (gate)
            {
                file = stream;
                indexAt = at;
                // A clip being saved may still be reading it: then it's left for .NET to clear away.
                if (!lent) foreach (var f in video) f.Block?.Release();
                this.video = null;
                this.audio = null;
            }
        }
        catch { try { stream.Dispose(); } catch { } throw; } // on a full drive, the last buffered bytes don't fit
    }

    /// What's in it. Hold a reference (Acquire) for as long as this is used.
    public FootagePart Read()
    {
        FileStream stream;
        lock (gate)
        {
            if (video != null && audio != null) { lent = true; return FootagePart.Of(video, audio); }
            stream = file ?? throw new RewindException("Part of the replay is gone.");
        }
        var handle = stream.SafeFileHandle;
        byte[] Get(long offset, int count)
        {
            var b = new byte[count];
            for (int n = 0; n < count;)
            {
                int got = RandomAccess.Read(handle, b.AsSpan(n), offset + n);
                if (got == 0) throw new RewindException("Part of the replay couldn't be read.");
                n += got;
            }
            return b;
        }
        var r = new BinaryReader(new MemoryStream(Get(indexAt, (int)(RandomAccess.GetLength(handle) - indexAt))));
        long position = 0;
        var frames = new (long Pts, int Size, bool IsKey)[r.ReadInt32()];
        var offsets = new long[frames.Length];
        for (int i = 0; i < frames.Length; i++)
        {
            frames[i] = (r.ReadInt64(), r.ReadInt32(), r.ReadBoolean());
            offsets[i] = position;
            position += frames[i].Size;
        }
        var tracks = new (SoundInfo, IReadOnlyList<(long, int)>, Func<int, byte[]>)[sounds.Length];
        for (int t = 0; t < sounds.Length; t++)
        {
            var packets = new (long Index, int Size)[r.ReadInt32()];
            var starts = new long[packets.Length];
            for (int i = 0; i < packets.Length; i++)
            {
                packets[i] = (r.ReadInt64(), r.ReadInt32());
                starts[i] = position;
                position += packets[i].Size;
            }
            tracks[t] = (sounds[t], packets, i => Get(starts[i], packets[i].Size));
        }
        return new FootagePart(frames, i => Get(offsets[i], frames[i].Size), tracks);
    }
}

/// Keeping replays on the drive, so they can go back for hours. `Limit`: how much room it may take; the oldest footage
/// goes first. `Reserve`: always left free on the drive.
sealed record LongReplay(long Limit, string Folder, long Reserve = 10_000_000_000)
{
    /// Kept with Rewind's other files, which the uninstaller removes.
    public static readonly string DefaultFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rewind", "Replay");

    /// Removes what a power cut left behind. These are Rewind's own temporary files, never clips.
    public static void RemoveLeftovers()
    {
        try { if (Directory.Exists(DefaultFolder)) Directory.Delete(DefaultFolder, recursive: true); }
        catch (Exception e) { Log.Error("old replay files", e); }
    }
}
