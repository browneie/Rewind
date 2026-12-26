using System.Collections.Concurrent;

namespace Rewind;

static class Ticks
{
    public static long ToVideo(long ticks) => (long)Math.Round(ticks * (double)Mp4Muxer.VideoTimescale / Clock.Second);
}

static class ClipWriter
{
    public static Task<double> WriteAsync(ReplaySnapshot snap, string path) => Task.Run(() => Write(snap, path));

    static double Write(ReplaySnapshot snap, string path)
    {
        using var held = snap;
        if (snap.IsEmpty) throw new RewindException("Nothing buffered yet.");
        var cfg = snap.Older.Count > 0 ? snap.Older[^1].Config : snap.Video[0].Config;
        long start = snap.Start, last = snap.End, end = last + Clock.Second / cfg.Fps;
        var parts = snap.Older.Select(c => c.Read()).Append(FootagePart.Of(snap.Video, snap.Audio)).ToList();
        var frames = new List<(long Pts, int Size, bool IsKey, Func<int, byte[]> Load, int Index)>();
        foreach (var p in parts)
            for (int i = 0; i < p.Video.Count; i++)
                if (p.Video[i].Pts >= start && p.Video[i].Pts <= last) frames.Add((p.Video[i].Pts, p.Video[i].Size, p.Video[i].IsKey, p.LoadVideo, i));
        if (frames.Count == 0 || !frames[0].IsKey) throw new RewindException("Nothing buffered yet.");

        using var mp4 = new Mp4Muxer(path, fastStart: true);
        int vt = mp4.AddVideo(cfg);

        // Audio: AAC packets only start every 1024 samples (21 ms), so each track starts at the packet nearest the
        // first video frame (within ±10.7 ms, which is all Windows' own players get, as they ignore edit lists)
        // and an edit list makes it exact in players that honour one (ffmpeg, browsers, QuickTime).
        // A track runs through every part it's in; two apps with one name are told apart by their order.
        bool apps = parts.Any(p => p.Sounds.Any(s => s.Info.App && s.Info.Heard));
        var names = new List<(string Name, bool App, int Nth)>();
        var byTrack = parts.Select(p =>
        {
            var seen = new Dictionary<(string, bool), int>();
            return p.Sounds.ToDictionary(s =>
            {
                var k = (s.Info.Name, s.Info.App);
                int nth = seen[k] = seen.GetValueOrDefault(k) + 1;
                return (s.Info.Name, s.Info.App, nth);
            });
        }).ToList();
        foreach (var app in new[] { false, true })
            foreach (var part in byTrack)
                foreach (var (key, s) in part)
                    if (key.App == app && s.Info.Heard && !(s.Info.Copy && apps) && !names.Contains(key)) names.Add(key);

        var tracks = new List<(int Track, double Lead, (Func<int, byte[]>? Load, int Index, int Size)[] Packets)>();
        foreach (var name in names)
        {
            var sounds = byTrack.Where(p => p.ContainsKey(name)).Select(p => p[name]).ToList();
            long origin = sounds[0].Info.Origin;
            double startSample = (start - origin) * (double)Audio.Rate / Clock.Second;
            double endSample = (end - origin) * (double)Audio.Rate / Clock.Second;
            long first = (long)Math.Round(startSample / Audio.AacFrame);
            long stop = (long)Math.Ceiling(endSample / Audio.AacFrame);
            double lead = startSample - first * (double)Audio.AacFrame;
            var data = new (Func<int, byte[]>? Load, int Index, int Size)[Math.Max(stop - first, 0)];
            bool any = false;
            foreach (var s in sounds)
            {
                // An app that went quiet and came back counts from another moment: its packets go in the nearest place.
                long shift = (long)Math.Round((s.Info.Origin - origin) * (double)Audio.Rate / Clock.Second / Audio.AacFrame) - first;
                for (int i = 0; i < s.Packets.Count; i++)
                {
                    long at = s.Packets[i].Index + shift;
                    if (at < 0 || at >= data.Length) continue;
                    data[at] = (s.Load, i, s.Packets[i].Size);
                    any = true;
                }
            }
            if (name.App && !any) continue; // an app not heard in this part
            int track = mp4.AddAudio(Audio.Rate, Audio.Channels, Audio.Bitrate, Audio.AacConfig,
                editMediaTime: (long)Math.Round(Math.Max(lead, 0)), delaySamples: (long)Math.Round(Math.Max(-lead, 0)), name: name.Name);
            tracks.Add((track, lead, data));
        }

        Func<int, byte[]> silence = _ => AacEncoder.SilentFrame;
        int vi = 0;
        var ai = new int[tracks.Count];
        while (true)
        {
            double vTime = vi < frames.Count ? Clock.Seconds(frames[vi].Pts - start) : double.MaxValue;
            int best = -1; double bestTime = vTime;
            for (int j = 0; j < tracks.Count; j++)
            {
                if (ai[j] >= tracks[j].Packets.Length) continue;
                double t = (ai[j] * (double)Audio.AacFrame - tracks[j].Lead) / Audio.Rate;
                if (t < bestTime) { bestTime = t; best = j; }
            }
            if (best < 0 && vi >= frames.Count) break;
            if (best < 0)
            {
                var f = frames[vi++];
                mp4.Write(vt, f.Size, Ticks.ToVideo(f.Pts - start), f.IsKey, f.Load, f.Index);
            }
            else
            {
                var (track, _, packets) = tracks[best];
                var p = packets[ai[best]];
                mp4.Write(track, p.Load == null ? AacEncoder.SilentFrame.Length : p.Size, (long)ai[best] * Audio.AacFrame, true, p.Load ?? silence, p.Index);
                ai[best]++;
            }
        }
        mp4.Finish();
        return Clock.Seconds(last - start);
    }

    /// Which sources go into which output track. System sound always comes first, so players that only
    /// play the first track still play the game.
    /// With the microphone mixed in, the microphone and the game sound are also kept apart, so the trimmer
    /// can leave either out.
    public static AudioTrack[][] AudioTracks(IEnumerable<AudioTrack> present, bool mixMic)
    {
        var list = present.Distinct().OrderBy(t => (int)t).ToArray();
        if (mixMic && list.Length > 1) return new[] { list, new[] { AudioTrack.Mic }, new[] { AudioTrack.System } };
        return list.Select(t => new[] { t }).ToArray();
    }
}

sealed class LiveRecorder
{
    public string Path { get; }
    public Action? RequestKeyframe { get; set; }

    readonly AudioTrack[][] groups;
    readonly BlockingCollection<object> queue = new(new ConcurrentQueue<object>());
    readonly Thread thread;
    readonly TaskCompletionSource<double> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly List<(AudioChunk chunk, AudioTrack track)> early = new();
    readonly Dictionary<uint, (int Track, AudioPipeline Pipeline)> apps = new();

    Mp4Muxer? mp4;
    CodecConfig? config;
    AudioPipeline? audio;
    int videoTrack;
    int[] audioTracks = Array.Empty<int>();
    long start, lastPts;
    Exception? failure;
    int waitingForKey;
    /// Called once, from the recorder's thread, when the recording has to stop: the drive is nearly full or can't be written.
    public Action<string>? OnProblem { get; set; }
    /// Recording stops with this much room left, enough to finish the file.
    public const long Reserve = 500_000_000;
    readonly long reserve;
    bool reported, skipping;
    // Frames waiting for a drive that can't keep up; past this, frames are left out instead of filling the memory.
    const long MostQueued = 256_000_000;
    long queued;
    /// Frames left out because the drive couldn't keep up.
    public int Dropped { get; private set; }

    public LiveRecorder(string path, IReadOnlyCollection<AudioTrack> tracks, bool mixMic, long reserve = Reserve)
    {
        Path = path;
        this.reserve = reserve;
        groups = ClipWriter.AudioTracks(tracks, mixMic);
        thread = new Thread(Run) { IsBackground = true, Name = "Rewind recorder" };
        thread.Start();
    }

    public void AppendVideo(EncodedFrame frame)
    {
        long waiting = Interlocked.Read(ref queued);
        // The frames after a missing one build on it, so skip ahead to a keyframe.
        if (waiting > MostQueued) skipping = true;
        else if (skipping && frame.IsKey && waiting < MostQueued / 2) skipping = false;
        if (skipping) { Dropped++; return; }
        if (queue.IsAddingCompleted) return;
        try { queue.Add(frame); Interlocked.Add(ref queued, frame.Size); } catch (InvalidOperationException) { }
    }

    void Problem(string message)
    {
        if (reported) return;
        reported = true;
        OnProblem?.Invoke(message);
    }

    /// Room left on the drive `path` is on; null when it doesn't say (network folders).
    public static long? FreeSpace(string path)
    {
        try { return new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch { return null; }
    }

    public void AppendAudio(AudioChunk chunk, AudioTrack track)
    {
        if (!queue.IsAddingCompleted) try { queue.Add((chunk, track)); } catch (InvalidOperationException) { }
    }

    public void AppendAppAudio(AudioChunk chunk, AppSound app)
    {
        if (!queue.IsAddingCompleted) try { queue.Add((chunk, app)); } catch (InvalidOperationException) { }
    }

    /// The first and last frame's times on the capture clock, once it's finished.
    public (double Start, double End)? Span => mp4 == null ? null : (Clock.Seconds(start), Clock.Seconds(lastPts));

    public Task<double> FinishAsync()
    {
        queue.CompleteAdding();
        return result.Task;
    }

    void Run()
    {
        try
        {
            long lastPump = 0, lastCheck = Clock.Now, lastFlush = lastCheck;
            while (!queue.IsCompleted)
            {
                if (queue.TryTake(out var item, 250))
                {
                    if (item is EncodedFrame f) Interlocked.Add(ref queued, -f.Size);
                    if (failure == null) Handle(item);
                }
                long now = Clock.Now;
                if (now - lastCheck >= 2 * Clock.Second)
                {
                    lastCheck = now;
                    if (FreeSpace(Path) < reserve) Problem("The drive is almost full");
                }
                if (failure == null && mp4 != null && now - lastFlush >= 5 * Clock.Second) { mp4.Flush(); lastFlush = Clock.Now; }
                if (failure == null && audio != null && now - lastPump >= Clock.Second / 4)
                {
                    lastPump = now;
                    audio.Pump(WriteAudio, now);
                    foreach (var a in apps.Values) a.Pipeline.Pump((_, index, packet) => mp4!.Write(a.Track, packet, index * Audio.AacFrame, true), now);
                }
            }
            if (failure != null) throw failure;
            if (mp4 == null) throw new RewindException("No video was captured. If the overlay was open, close it to record: the picture is held while it's open.");
            long endPts = lastPts + Clock.Second / Math.Max(config!.Fps, 1);
            audio!.Finish(WriteAudio, endPts);
            foreach (var a in apps.Values) a.Pipeline.Finish((_, index, packet) => mp4.Write(a.Track, packet, index * Audio.AacFrame, true), endPts);
            if (apps.Count > 0)
                for (int g = 0; g < groups.Length; g++)
                    if (SoundNames.IsPlainCopy(groups, g)) mp4.Omit(audioTracks[g]);
            mp4.Finish();
            result.SetResult(Clock.Seconds(lastPts - start));
        }
        catch (Exception e)
        {
            Log.Error("recording", e);
            queue.CompleteAdding();
            Problem(e.Message);
            if (mp4 == null) { result.TrySetException(e); return; }
            // Keep what was recorded until then.
            mp4.Keep();
            try
            {
                double seconds = Mp4Muxer.Recover(Path);
                if (seconds > 0) result.TrySetResult(seconds); else result.TrySetException(e);
            }
            catch (Exception r)
            {
                Log.Error("finishing a recording that was cut off", r);
                result.TrySetException(new RewindException(e.Message + " Rewind will try to finish the recording the next time it opens."));
            }
        }
        finally
        {
            audio?.Dispose();
            foreach (var a in apps.Values) a.Pipeline.Dispose();
        }
    }

    void WriteAudio(int group, long index, byte[] packet) => mp4!.Write(audioTracks[group], packet, index * Audio.AacFrame, true);

    void Handle(object item)
    {
        try
        {
            if (item is EncodedFrame f) HandleVideo(f);
            else if (item is ValueTuple<AudioChunk, AudioTrack> a) HandleAudio(a.Item1, a.Item2);
            else if (item is ValueTuple<AudioChunk, AppSound> app) HandleApp(app.Item1, app.Item2);
        }
        catch (Exception e)
        {
            failure = e;
            queue.CompleteAdding(); // the rest can't be written; Run finishes what there is
        }
    }

    void HandleVideo(EncodedFrame f)
    {
        if (mp4 == null)
        {
            if (!f.IsKey)
            {
                if (waitingForKey++ % 30 == 0) RequestKeyframe?.Invoke();
                return;
            }
            config = f.Config;
            start = f.Pts;
            mp4 = new Mp4Muxer(Path, fastStart: false);
            videoTrack = mp4.AddVideo(config);
            audioTracks = groups.Select(g => mp4.AddAudio(Audio.Rate, Audio.Channels, Audio.Bitrate, Audio.AacConfig, name: SoundNames.Of(g))).ToArray();
            audio = new AudioPipeline(groups, start);
            foreach (var (c, t) in early) audio.Add(c, t);
            early.Clear();
        }
        if (!ReferenceEquals(f.Config, config)) return; // capture restarted mid-recording; can't splice
        mp4.Write(videoTrack, f.Data, Ticks.ToVideo(f.Pts - start), f.IsKey);
        lastPts = f.Pts;
        long shown = f.Pts + Clock.Second / Math.Max(config.Fps, 1);
        audio!.NoteMedia(shown);
        foreach (var a in apps.Values) a.Pipeline.NoteMedia(shown);
    }

    /// An app gets its own track from when it's first heard; the track starts that far into the recording.
    void HandleApp(AudioChunk c, AppSound app)
    {
        if (mp4 == null) return;
        if (!apps.TryGetValue(app.Pid, out var t))
        {
            if (!AppSound.IsLoud(c) || apps.Count >= AppAudioWatcher.Most) return;
            long origin = Math.Max(c.Pts, start);
            int track = mp4.AddAudio(Audio.Rate, Audio.Channels, Audio.Bitrate, Audio.AacConfig,
                                     delaySamples: Audio.FrameAt(origin, start), name: app.Name);
            apps[app.Pid] = t = (track, new AudioPipeline(new[] { new[] { AudioTrack.System } }, origin));
        }
        t.Pipeline.Add(c, AudioTrack.System);
    }

    void HandleAudio(AudioChunk c, AudioTrack track)
    {
        if (audio == null)
        {
            // Keep a couple of seconds so audio from just before the first keyframe isn't lost.
            early.Add((c, track));
            if (early[0].chunk.Pts < c.Pts - 2 * Clock.Second) early.RemoveAt(0);
            return;
        }
        audio.Add(c, track);
    }
}
