using System.Collections.Concurrent;

namespace Rewind;

sealed record AudioPackets(SoundInfo Info, List<(long Index, byte[] Data)> Packets);

/// What a clip is written from. `Older`: parts that come before `Video`, oldest first (long replays); the first may only
/// be there for the sound it ends with. Dispose lets go of them (ClipWriter does).
/// `Start` and `End`: the clip's first and last frame. The first is always a keyframe.
sealed record ReplaySnapshot(List<ReplayChunk> Older, List<EncodedFrame> Video, List<AudioPackets> Audio, long Start, long End) : IDisposable
{
    public bool IsEmpty => End <= Start;
    public double Seconds => IsEmpty ? 0 : Clock.Seconds(End - Start);
    bool disposed;
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var c in Older) c.Release();
        foreach (var f in Video) f.Block?.Release();
    }
}

/// A run of footage without gaps. Times are on the capture clock.
sealed record ReplayStretch(long Start, long End, long Bytes, string Game, bool IsCurrent);

/// Rolling buffer of already-encoded video and sound. Always starts on a keyframe, so a clip can be written without
/// re-encoding.
///
/// It's all in memory, unless long replays are on (`Long`): then only the newest minute is, and older footage is cut into
/// chunks that go to the drive. Only what was on screen while a game was in front (`SetInGame`) may be written there; the
/// rest stays in memory and is dropped once it's older than `Duration`, which leaves a gap that no clip runs across.
sealed class ReplayBuffer
{
    public const double InMemory = 60, ChunkLength = 10;
    /// Chunks waiting for a slow drive, before giving up on it.
    const long MostWaiting = 256_000_000;

    readonly object gate = new();
    readonly List<EncodedFrame> video = new();
    internal FootageMemory Memory { get; init; } = new(4_000_000);
    long videoBytes, audioBytes;
    double duration = 120;
    AudioTrack[][] groups = { new[] { AudioTrack.System }, new[] { AudioTrack.Mic } };
    AudioPipeline? pipeline;
    List<(long Index, byte[] Data)>[] packets = { new(), new() };
    static readonly long PumpInterval = Clock.Second / 4;
    long lastPump;

    LongReplay? longReplay;
    readonly List<ReplayChunk> chunks = new();
    /// When a game was in front; the last one is open (To is long.MaxValue) while one still is.
    readonly List<(long From, long To, string Name)> inGame = new();
    long waiting;
    /// The drive is full, too slow or gone: everything stays in memory until the next game or restart.
    bool driveFailed;
    /// Called once when that happens, from a background thread.
    public Action<string>? OnDriveProblem { get; set; }

    /// An app's own track: encoded from when it first made sound. `Loud` notes when it was heard (every half
    /// second at most), so a clip only gets the tracks of apps heard in it.
    sealed class AppTrack(string name, long origin) : IDisposable
    {
        public readonly string Name = name;
        public readonly AudioPipeline Pipeline = new(new[] { new[] { AudioTrack.System } }, origin);
        public readonly List<(long Index, byte[] Data)> Packets = new();
        public readonly List<long> Loud = new();
        public void Dispose() => Pipeline.Dispose();
    }
    readonly Dictionary<uint, AppTrack> apps = new();

    public double Duration
    {
        get { lock (gate) return duration; }
        set { lock (gate) { duration = value; TrimLocked(); } }
    }

    /// Null: replays stay in memory.
    public LongReplay? Long
    {
        get { lock (gate) return longReplay; }
        set
        {
            lock (gate)
            {
                if (value == longReplay) return;
                driveFailed = false;
                longReplay = value;
                if (value == null) ReleaseLocked(chunks.Count);
            }
        }
    }

    /// Which game is in front, so what's on screen may go to the drive: null for none, "" for anything at all. The last
    /// 3 seconds before it stops don't count: by the time Rewind notices that another app came forward, it has already
    /// been on screen for a moment.
    public void SetInGame(string? game, long at)
    {
        lock (gate)
        {
            bool open = inGame.Count > 0 && inGame[^1].To == long.MaxValue;
            if ((open ? inGame[^1].Name : null) == game) return;
            if (open)
            {
                var last = inGame[^1];
                inGame.RemoveAt(inGame.Count - 1);
                if (at - 3 * Clock.Second > last.From) inGame.Add((last.From, at - 3 * Clock.Second, last.Name));
            }
            if (game == null) return;
            inGame.Add((at, long.MaxValue, game));
            driveFailed = false;
        }
    }

    public void SetAudioGroups(AudioTrack[][] value)
    {
        lock (gate)
        {
            if (Same(groups, value)) return;
            groups = value;
            ResetAudioLocked();
        }
    }

    static bool Same(AudioTrack[][] a, AudioTrack[][] b) =>
        a.Length == b.Length && a.Zip(b).All(p => p.First.SequenceEqual(p.Second));

    void ResetAudioLocked()
    {
        pipeline?.Dispose();
        pipeline = null;
        packets = groups.Select(_ => new List<(long, byte[])>()).ToArray();
        foreach (var a in apps.Values) a.Dispose();
        apps.Clear();
        audioBytes = 0;
    }

    public void Append(EncodedFrame frame)
    {
        lock (gate)
        {
            if (video.Count == 0 && !frame.IsKey) return;
            // A new encoder session (capture restarted) can't be spliced onto the old one.
            if (video.Count > 0 && !ReferenceEquals(video[^1].Config, frame.Config))
            {
                if (!frame.IsKey) return;
                InterruptLocked();
            }
            video.Add(Memory.Keep(frame));
            videoBytes += frame.Size;
            pipeline?.NoteMedia(frame.Pts);
            foreach (var a in apps.Values) a.Pipeline.NoteMedia(frame.Pts);
            PumpLocked(force: false);
            TrimLocked();
        }
    }

    public void AppendAudio(AudioChunk chunk, AudioTrack track)
    {
        lock (gate)
        {
            if (!groups.Any(g => g.Contains(track))) return;
            pipeline ??= new AudioPipeline(groups, chunk.Pts);
            pipeline.Add(chunk, track);
            PumpLocked(force: false);
        }
    }

    public void AppendAppAudio(AudioChunk chunk, AppSound app)
    {
        lock (gate)
        {
            bool loud = AppSound.IsLoud(chunk);
            if (!apps.TryGetValue(app.Pid, out var t))
            {
                if (!loud || video.Count == 0) return;
                apps[app.Pid] = t = new AppTrack(app.Name, chunk.Pts);
            }
            t.Pipeline.Add(chunk, AudioTrack.System);
            if (loud && (t.Loud.Count == 0 || chunk.Pts - t.Loud[^1] > Clock.Second / 2)) t.Loud.Add(chunk.Pts);
            PumpLocked(force: false);
        }
    }

    /// How many seconds can be in memory.
    double Span => longReplay == null ? duration : Math.Max(duration, InMemory + ChunkLength);

    void PumpLocked(bool force)
    {
        long now = Clock.Now;
        if ((pipeline == null && apps.Count == 0) || (!force && now - lastPump < PumpInterval)) return;
        lastPump = now;
        pipeline?.Pump(EmitLocked, now);
        long keep = (long)((Span + 2) * Audio.Rate / Audio.AacFrame);
        foreach (var a in apps.Values)
            a.Pipeline.Pump((_, index, data) =>
            {
                a.Packets.Add((index, data));
                audioBytes += data.Length;
                TrimPacketsLocked(a.Packets, index - keep);
            }, now);
    }

    void EmitLocked(int group, long index, byte[] data)
    {
        packets[group].Add((index, data));
        audioBytes += data.Length;
        long keep = (long)((Span + 2) * Audio.Rate / Audio.AacFrame);
        TrimPacketsLocked(packets[group], index - keep);
    }

    void TrimLocked()
    {
        if (video.Count == 0) return;
        long newest = video[^1].Pts;
        while (video.Count > 0)
        {
            long front = video[0].Pts;
            bool drive = longReplay != null && !driveFailed;
            int g = drive ? inGame.FindIndex(x => x.From <= front && front < x.To) : -1;
            if (g >= 0)
            {
                long keep = (long)(Math.Min(InMemory, duration) * Clock.Second);
                if (newest - front < keep + (long)(ChunkLength * Clock.Second)) break;
                int end = NextCutLocked(Math.Min(newest - keep, inGame[g].To));
                if (end > 0) { ChunkLocked(end, video[end].Pts, inGame[g].Name); continue; }
                if (inGame[g].To > newest - keep) break; // a keyframe is still to come
            }
            // Keep from the last keyframe at or before the cutoff, so the clip is at least `duration` long, and
            // everything from the next game on.
            long cutoff = newest - (long)(duration * Clock.Second);
            int n = drive ? inGame.FindIndex(x => x.From > front) : -1;
            long next = n >= 0 ? inGame[n].From : long.MaxValue;
            int cut = 0;
            for (int i = 0; i < video.Count && video[i].Pts <= cutoff; i++)
            {
                if (!video[i].IsKey) continue;
                cut = i;
                if (i > 0 && video[i].Pts >= next) break;
            }
            if (cut == 0) break;
            DropLocked(cut);
        }
        if (video.Count == 0) return;
        while (inGame.Count > 0 && inGame[0].To < video[0].Pts) inGame.RemoveAt(0);
        // Chunks the drive didn't take only count as far back as a replay in memory goes.
        while (driveFailed && chunks.FindIndex(c => !c.OnDrive && c.End < newest - (long)(duration * Clock.Second)) is >= 0 and var old)
        {
            var c = chunks[old];
            chunks.RemoveAt(old);
            Drive.Do(c.Release);
        }
        if (pipeline != null)
        {
            // Audio from a little before the first frame is kept: a clip needs one packet of lead-in.
            long first = (long)Math.Floor((video[0].Pts - pipeline.Origin) * (double)Audio.Rate / Clock.Second / Audio.AacFrame) - 2;
            for (int g = 0; g < packets.Length; g++) TrimPacketsLocked(packets[g], first);
        }
        foreach (var (pid, a) in apps.ToList())
        {
            long first = (long)Math.Floor((video[0].Pts - a.Pipeline.Origin) * (double)Audio.Rate / Clock.Second / Audio.AacFrame) - 2;
            TrimPacketsLocked(a.Packets, first);
            int heard = a.Loud.FindIndex(t => t >= video[0].Pts);
            a.Loud.RemoveRange(0, heard < 0 ? a.Loud.Count : heard);
            if (a.Loud.Count > 0) continue;
            // Not heard in the whole buffer: dropped until it makes sound again.
            foreach (var x in a.Packets) audioBytes -= x.Data.Length;
            a.Dispose();
            apps.Remove(pid);
        }
    }

    /// Where to end the next chunk: at the last keyframe that makes it ChunkLength or shorter, or else the first there
    /// is. 0 when there's none.
    int NextCutLocked(long limit)
    {
        long longest = video[0].Pts + (long)(ChunkLength * Clock.Second);
        int cut = 0;
        for (int i = 1; i < video.Count && video[i].Pts <= limit && (video[i].Pts <= longest || cut == 0); i++)
            if (video[i].IsKey) cut = i;
        return cut;
    }

    void DropLocked(int count)
    {
        for (int i = 0; i < count; i++)
        {
            videoBytes -= video[i].Size;
            video[i].Block?.Release();
        }
        video.RemoveRange(0, count);
    }

    /// Cuts the first `count` frames and their sound off as a chunk, and hands it to the drive.
    void ChunkLocked(int count, long end, string game)
    {
        var config = longReplay!;
        long start = video[0].Pts;
        List<(long, byte[])> Take(List<(long Index, byte[] Data)> list, long origin)
        {
            int n = list.FindIndex(p => origin + p.Index * Audio.AacFrame * Clock.Second / Audio.Rate >= end);
            if (n < 0) n = list.Count;
            var part = list.GetRange(0, n);
            list.RemoveRange(0, n);
            foreach (var p in part) audioBytes -= p.Data.Length;
            return part;
        }
        var sound = new List<AudioPackets>();
        if (pipeline != null)
            for (int g = 0; g < packets.Length; g++)
                sound.Add(new(new(pipeline.Origin, SoundNames.Of(groups[g]), false, SoundNames.IsPlainCopy(groups, g), true), Take(packets[g], pipeline.Origin)));
        foreach (var a in apps.Values)
            sound.Add(new(new(a.Pipeline.Origin, a.Name, true, false, a.Loud.Any(t => t >= start && t < end)), Take(a.Packets, a.Pipeline.Origin)));
        var chunk = new ReplayChunk(video.GetRange(0, count), sound, end, game);
        DropLocked(count);
        chunks.Add(chunk);
        waiting += chunk.Bytes;
        if (waiting > MostWaiting) FailLocked("The drive is too slow");
        chunk.Acquire();
        Drive.Do(() => Store(chunk, config));
    }

    void Store(ReplayChunk chunk, LongReplay config)
    {
        bool skip;
        lock (gate) skip = driveFailed || longReplay == null;
        string? problem = null;
        if (!skip)
            try { chunk.WriteTo(config.Folder); }
            catch (Exception e) { problem = e.Message.TrimEnd('.'); }
        long free = LiveRecorder.FreeSpace(config.Folder) ?? long.MaxValue;
        lock (gate)
        {
            waiting -= chunk.Bytes;
            long total = chunks.Sum(c => c.Bytes), freed = 0;
            int gone = 0;
            while (gone < chunks.Count - 1 && (total > config.Limit || free < config.Reserve - freed))
            {
                long b = chunks[gone++].Bytes;
                total -= b;
                freed += b;
            }
            ReleaseLocked(gone);
            if (!skip && free < config.Reserve - freed) problem ??= "The drive is almost full";
            if (problem != null) FailLocked(problem);
        }
        chunk.Release();
    }

    void FailLocked(string why)
    {
        if (driveFailed) return;
        driveFailed = true;
        Drive.Do(() => OnDriveProblem?.Invoke(why));
    }

    /// Lets go of the oldest chunks, away from the lock, as that removes their files.
    void ReleaseLocked(int count)
    {
        var gone = chunks.GetRange(0, count);
        chunks.RemoveRange(0, count);
        if (gone.Count > 0) Drive.Do(() => { foreach (var c in gone) c.Release(); });
    }

    /// The thread that writes chunks: one for all buffers, so nothing else waits for the drive.
    static class Drive
    {
        static readonly BlockingCollection<Action> work = new();
        static Drive() => new Thread(() =>
        {
            foreach (var job in work.GetConsumingEnumerable())
                try { job(); } catch (Exception e) { Log.Error("replay on the drive", e); }
        }) { IsBackground = true, Name = "Rewind replay drive", Priority = ThreadPriority.BelowNormal }.Start();
        public static void Do(Action job) => work.Add(job);
    }

    /// Waits for what's been handed to the drive (self-test).
    public static void WaitForDrive()
    {
        for (int i = 0; i < 2; i++) // writing a chunk can queue the removal of older ones
        {
            using var done = new ManualResetEventSlim();
            Drive.Do(done.Set);
            done.Wait();
        }
    }

    void TrimPacketsLocked(List<(long Index, byte[] Data)> list, long before)
    {
        int n = 0;
        while (n < list.Count && list[n].Index < before) { audioBytes -= list[n].Data.Length; n++; }
        if (n > 0) list.RemoveRange(0, n);
    }

    /// Where the chunks that lead up to `time` without a gap begin, among the first `count`.
    int RunLocked(long time, int count)
    {
        int from = count;
        while (from > 0 && chunks[from - 1].End == time) time = chunks[--from].Start;
        return from;
    }

    /// The last `seconds`, or as much of them as there is without a gap. Null: the replay length.
    public ReplaySnapshot Snapshot(double? seconds = null)
    {
        lock (gate)
        {
            if (video.Count == 0) return new(new(), new(), new(), 0, 0);
            PumpLocked(force: true); // encode the latest audio so the clip doesn't end early
            long first = video[0].Pts, last = video[^1].Pts;
            double length = seconds ?? duration;
            long cutoff = length > 1e9 ? long.MinValue : last - (long)(length * Clock.Second);
            // The chunk it starts in, and the one before that for the sound from just before the clip.
            int run = RunLocked(first, chunks.Count), from = chunks.Count;
            long start = first;
            if (first <= cutoff) start = video.FindLast(f => f.IsKey && f.Pts <= cutoff)?.Pts ?? first;
            else if (run < chunks.Count)
            {
                from = Math.Max(chunks.FindLastIndex(c => c.Start <= cutoff), run);
                start = chunks[from].Keys.LastOrDefault(k => k <= cutoff, chunks[from].Start);
            }
            var older = chunks.GetRange(Math.Max(from - 1, run), chunks.Count - Math.Max(from - 1, run));
            foreach (var c in older) c.Acquire();
            foreach (var f in video) f.Block?.Acquire();

            var audio = new List<AudioPackets>();
            if (pipeline != null)
                for (int g = 0; g < packets.Length; g++)
                    audio.Add(new(new(pipeline.Origin, SoundNames.Of(groups[g]), false, SoundNames.IsPlainCopy(groups, g), true), new(packets[g])));
            long since = Math.Max(first, start) - Clock.Second;
            foreach (var a in apps.Values)
                audio.Add(new(new(a.Pipeline.Origin, a.Name, true, false, a.Loud.Any(t => t >= since && t <= last)), new(a.Packets)));
            return new(older, new(video), audio, start, last);
        }
    }

    /// One of `Stretches`, whole.
    public ReplaySnapshot Snapshot(ReplayStretch stretch)
    {
        if (stretch.IsCurrent) return Snapshot(double.PositiveInfinity);
        lock (gate)
        {
            var part = chunks.Where(c => c.Start >= stretch.Start && c.End <= stretch.End).ToList();
            foreach (var c in part) c.Acquire();
            return part.Count == 0 ? new(part, new(), new(), 0, 0) : new(part, new(), new(), part[0].Start, part[^1].End);
        }
    }

    /// The footage there is, newest first, split where it has gaps.
    public List<ReplayStretch> Stretches()
    {
        lock (gate)
        {
            var list = new List<ReplayStretch>();
            int rest = chunks.Count;
            long Sum(int from, int to) { long b = 0; for (int i = from; i < to; i++) b += chunks[i].Bytes; return b; }
            if (video.Count > 0)
            {
                int run = RunLocked(video[0].Pts, rest);
                list.Add(new(run < rest ? chunks[run].Start : video[0].Pts, video[^1].Pts, videoBytes + audioBytes + Sum(run, rest), "", true));
                rest = run;
            }
            while (rest > 0)
            {
                var last = chunks[rest - 1];
                int run = RunLocked(last.End, rest);
                list.Add(new(chunks[run].Start, last.End, Sum(run, rest), last.Game, false));
                rest = run;
            }
            return list;
        }
    }

    /// Forgets everything, chunks on the drive too.
    public void Clear()
    {
        lock (gate)
        {
            DropLocked(video.Count);
            Memory.Clear();
            ReleaseLocked(chunks.Count);
            ResetAudioLocked();
        }
    }

    /// Capture is restarting, and new frames can't follow the old ones in one clip. Long replays keep what they have.
    public void Interrupt()
    {
        lock (gate)
        {
            InterruptLocked();
            ResetAudioLocked();
        }
    }

    void InterruptLocked()
    {
        if (longReplay != null) PumpLocked(force: true);
        while (longReplay != null && !driveFailed && video.Count > 0)
        {
            long front = video[0].Pts;
            int g = inGame.FindIndex(x => x.From <= front && front < x.To);
            if (g >= 0)
            {
                int cut = NextCutLocked(inGame[g].To);
                if (cut > 0) { ChunkLocked(cut, video[cut].Pts, inGame[g].Name); continue; }
                int count = video.FindIndex(f => f.Pts > inGame[g].To);
                if (count < 0) count = video.Count;
                if (count < 2) break;
                ChunkLocked(count, video[count - 1].Pts, inGame[g].Name);
                int key = video.FindIndex(f => f.IsKey);
                if (key < 0) break;
                DropLocked(key);
            }
            else
            {
                int next = inGame.FindIndex(x => x.From > front);
                int key = next < 0 ? -1 : video.FindIndex(f => f.IsKey && f.Pts >= inGame[next].From);
                if (key < 0) break;
                DropLocked(key);
            }
        }
        DropLocked(video.Count);
    }

    public double BufferedSeconds
    {
        get
        {
            lock (gate)
            {
                if (video.Count == 0) return 0;
                int run = RunLocked(video[0].Pts, chunks.Count);
                return Math.Min(Clock.Seconds(video[^1].Pts - (run < chunks.Count ? chunks[run].Start : video[0].Pts)), duration);
            }
        }
    }

    /// Bytes held in memory.
    public long Bytes { get { lock (gate) return videoBytes; } }

    public long AudioBytes { get { lock (gate) return audioBytes; } }
}

sealed class MediaRouter
{
    public ReplayBuffer Replay { get; } = new();
    readonly object gate = new();
    bool bufferReplay;
    LiveRecorder? recorder;

    public bool BufferReplay
    {
        get { lock (gate) return bufferReplay; }
        set { lock (gate) bufferReplay = value; }
    }

    public LiveRecorder? Recorder
    {
        get { lock (gate) return recorder; }
        set { lock (gate) recorder = value; }
    }

    public void Video(EncodedFrame frame)
    {
        bool rep; LiveRecorder? rec;
        lock (gate) { rep = bufferReplay; rec = recorder; }
        if (rep) Replay.Append(frame);
        rec?.AppendVideo(frame);
    }

    public void Audio(AudioChunk chunk, AudioTrack track)
    {
        bool rep; LiveRecorder? rec;
        lock (gate) { rep = bufferReplay; rec = recorder; }
        if (rep) Replay.AppendAudio(chunk, track);
        rec?.AppendAudio(chunk, track);
    }

    public void AppAudio(AudioChunk chunk, AppSound app)
    {
        bool rep; LiveRecorder? rec;
        lock (gate) { rep = bufferReplay; rec = recorder; }
        if (rep) Replay.AppendAppAudio(chunk, app);
        rec?.AppendAppAudio(chunk, app);
    }
}
