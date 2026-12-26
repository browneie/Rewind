using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.Mathematics;
using Vortice.MediaFoundation;

namespace Rewind;

static class SelfTest
{
    /// The parts that need no graphics card or sound, for GitHub's Windows machines.
    public static int RunBasic(string dir)
    {
        Directory.CreateDirectory(dir);
        bool ok = TestRecovery(dir);
        ok &= TestLongReplay(dir);
        ok &= TestCleanup(dir);
        ok &= TestGames(dir);
        ok &= TestTwins(dir);
        ok &= TestMarks(dir);
        ok &= TestSessionNote();
        ok &= TestWindowsGames();
        ok &= TestRename(dir);
        ok &= TestInputs();
        ok &= TestPhone(dir);
        ok &= TestGif();
        ok &= TestFormats();
        ok &= TestBlurRules();
        ok &= TestRecorders();
        ok &= TestHdr();
        ok &= TestBackdrop();
        ok &= TestWhatsNew();
        ok &= TestBackup(dir);
        Console.WriteLine(ok ? "basic selftest passed" : "basic selftest FAILED");
        return ok ? 0 : 1;
    }

    /// Replays kept on the drive (ReplayBuffer.Long): every frame and sound packet comes back as it went in, only what was
    /// on screen during a game is written, and nothing is left behind. Doesn't use the encoders.
    static bool TestLongReplay(string dir)
    {
        bool ok = true;
        void Check(bool good, string what) { if (!good) { Console.WriteLine("FAIL long replay: " + what); ok = false; } }
        string folder = Path.Combine(dir, "selftest-long"), path = Path.Combine(dir, "selftest-long.mp4");
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        File.Delete(path);
        static CodecConfig Config() => new()
        {
            Codec = VideoCodec.H264, Width = 640, Height = 360, Fps = 30,
            Sps = new byte[] { 0x67, 0x42, 0x00, 0x1E, 0x95 }, Pps = new byte[] { 0x68, 0xCE, 0x3C, 0x80 },
        };
        const int fps = 30, seconds = 70;
        long t0 = 1000 * Clock.Second;
        long At(double s) => t0 + (long)(s * Clock.Second);
        var config = Config();
        var frames = Enumerable.Range(0, fps * seconds).Select(i =>
            new EncodedFrame(t0 + i * Clock.Second / fps, i % fps == 0, Enumerable.Repeat((byte)i, 1000).Concat(BitConverter.GetBytes(i)).ToArray(), config)).ToList();
        void Play(ReplayBuffer r, double from = 0, double to = seconds)
        {
            foreach (var f in frames.Where(f => f.Pts >= At(from) && f.Pts < At(to))) r.Append(f);
            ReplayBuffer.WaitForDrive();
        }
        ReplayBuffer Buffer(long limit = long.MaxValue, string? to = null, bool game = true)
        {
            var r = new ReplayBuffer { Duration = 5, Long = new LongReplay(limit, to ?? folder, Reserve: 0) };
            if (game) r.SetInGame("Roblox", t0);
            return r;
        }
        int Files() => Directory.Exists(folder) ? Directory.GetFiles(folder).Length : 0;
        // The clip's frames are these ones, unchanged and in order, with the keyframes marked.
        bool Saved(ReplaySnapshot snap, int first, int count)
        {
            ClipWriter.WriteAsync(snap, path).GetAwaiter().GetResult();
            var v = Mp4Reader.Open(path).Video!;
            var bytes = File.ReadAllBytes(path);
            return v.Count == count && Enumerable.Range(0, count).All(i =>
                v.IsSync(i) == frames[first + i].IsKey && bytes.AsSpan((int)v.Offsets[i], v.Sizes[i]).SequenceEqual(frames[first + i].Data));
        }

        // All of it a game: 5 to 15 s in memory, the rest on the drive, and one clip across both.
        var whole = Buffer();
        Play(whole);
        Check(Files() == 6 && whole.Bytes < frames.Sum(f => (long)f.Size) / 4, $"{Files()} files, {whole.Bytes} bytes in memory");
        Check(Math.Abs(whole.BufferedSeconds - 5) < 0.1 && whole.Stretches().Count == 1, $"buffered {whole.BufferedSeconds} s");
        Check(Saved(whole.Snapshot(double.PositiveInfinity), 0, frames.Count), "frames are missing or changed");
        // Partway into a chunk, exactly where one starts, and in memory only.
        foreach (double length in new[] { 42.5, 40, 5 })
        {
            var snap = whole.Snapshot(length);
            int first = (int)((snap.Start - t0) * fps / Clock.Second);
            Check(snap.Seconds >= length && snap.Seconds < length + 1.1 && Saved(snap, first, frames.Count - first), $"{length} s came out as {snap.Seconds} s");
        }
        // Cleared while a clip is being saved: the clip still has everything, then the files go.
        var saving = whole.Snapshot(double.PositiveInfinity);
        whole.Clear();
        ReplayBuffer.WaitForDrive();
        Check(Files() > 0 && Saved(saving, 0, frames.Count), "clearing broke a save");
        Check(Files() == 0, $"{Files()} files left after clearing");

        // Another app in front from 20 to 45 s: that never reaches the drive, and no clip runs across it.
        var split = Buffer();
        Play(split, to: 20);
        split.SetInGame(null, At(20));
        Play(split, 20, 45);
        split.SetInGame("Minecraft", At(45));
        Play(split, 45);
        var parts = split.Stretches();
        Check(parts.Count == 2 && parts[1].Start == t0 && parts[1].Game == "Roblox" && parts[1].End >= At(15) && parts[1].End <= At(17)
            && parts[0].Start >= At(45) && parts[0].Start <= At(46), "parts: " + string.Join(", ", parts));
        if (parts.Count == 2)
        {
            Check(Saved(split.Snapshot(parts[1]), 0, frames.Count(f => f.Pts < parts[1].End)), "the earlier part didn't save");
            using var now = split.Snapshot(double.PositiveInfinity);
            Check(now.Start == parts[0].Start, "a clip ran across a gap");
        }
        // Capture restarts: what there is stays, as a part of its own, and new footage doesn't join it.
        split.Interrupt();
        ReplayBuffer.WaitForDrive();
        parts = split.Stretches();
        Check(parts.Count == 2 && !parts[0].IsCurrent && parts[0].End == frames[^1].Pts && split.BufferedSeconds == 0, "after a restart: " + string.Join(", ", parts));
        var other = Config();
        for (int i = 0; i < 60; i++) split.Append(new EncodedFrame(At(seconds) + i * Clock.Second / fps, i % fps == 0, new byte[] { 1 }, other));
        Check(split.Stretches().Count == 3 && split.BufferedSeconds < 2, "footage from after a restart joined the old");
        split.Long = null;
        ReplayBuffer.WaitForDrive();
        Check(Files() == 0, $"turning it off left {Files()} files");

        // No game at all: nothing on the drive, and the replay works as it always did.
        var plain = Buffer(game: false);
        Play(plain);
        using (var snap = plain.Snapshot(double.PositiveInfinity))
            Check(Files() == 0 && Math.Abs(plain.BufferedSeconds - 5) < 0.1 && snap.Seconds < 6.1, "without a game");

        var limited = Buffer(limit: 1_000_000);
        Play(limited);
        Check(Files() is > 0 and <= 3 && Math.Abs(limited.BufferedSeconds - 5) < 0.1, $"{Files()} files with a 1 MB limit");
        limited.Clear();

        // A folder that can't be made: one notice, and the replay goes on from memory.
        int notices = 0;
        var broken = Buffer(to: Path.Combine(path, "no"));
        broken.OnDriveProblem = _ => Interlocked.Increment(ref notices);
        for (int t = 0; t < seconds; t += 10) Play(broken, t, t + 10); // time for the drive to answer, as in real use
        ReplayBuffer.WaitForDrive();
        using (var snap = broken.Snapshot(double.PositiveInfinity))
            Check(notices == 1 && Math.Abs(broken.BufferedSeconds - 5) < 0.1 && snap.Seconds < 6.1, $"{notices} notices, {snap.Seconds} s with a broken drive");

        // Sound from a chunk on the drive runs on into memory without a packet lost or out of place.
        var info = new SoundInfo(t0, "All sound", App: false, Copy: false, Heard: true);
        List<(long, byte[])> Packets(int from, int to) => Enumerable.Range(from, to - from).Select(i => ((long)i, BitConverter.GetBytes(i))).ToList();
        int cut = (int)Math.Ceiling(10.0 * Audio.Rate / Audio.AacFrame), last = (int)(21.0 * Audio.Rate / Audio.AacFrame);
        var chunk = new ReplayChunk(frames.GetRange(0, 300), new[] { new AudioPackets(info, Packets(0, cut)) }, At(10), "Roblox");
        chunk.WriteTo(folder);
        Check(chunk.OnDrive && Files() == 1, "the chunk isn't on the drive");
        Check(Saved(new ReplaySnapshot(new() { chunk }, frames.GetRange(300, 300), new() { new(info, Packets(cut, last)) }, At(2), frames[599].Pts), 60, 540), "frames around sound");
        var sound = Mp4Reader.Open(path).AudioTracks.Single();
        var file = File.ReadAllBytes(path);
        int start = (int)Math.Round(2.0 * Audio.Rate / Audio.AacFrame);
        Check(sound.Name == "All sound" && sound.Count > 840 && Enumerable.Range(0, sound.Count).All(i => BitConverter.ToInt32(file, (int)sound.Offsets[i]) == start + i), "sound packets");
        Check(Files() == 0, "the chunk outlived its clip");

        Directory.Delete(folder, recursive: true);
        File.Delete(path);
        return ok;
    }

    /// A recording that was cut off is finished from its index, up to the last sample that made it to the drive.
    static bool TestRecovery(string dir)
    {
        bool ok = true;
        void Check(bool good, string what) { if (!good) { Console.WriteLine("FAIL recovery: " + what); ok = false; } }
        var path = Path.Combine(dir, "selftest-cut-off.mp4");
        var index = path + Mp4Muxer.JournalSuffix;
        var config = new CodecConfig
        {
            Codec = VideoCodec.H264, Width = 640, Height = 360, Fps = 60,
            Sps = new byte[] { 0x67, 0x42, 0x00, 0x1E, 0x95 }, Pps = new byte[] { 0x68, 0xCE, 0x3C, 0x80 },
        };
        static byte[] Frame(int i) => Enumerable.Repeat((byte)i, 100 + i).ToArray();
        void Record(int frames)
        {
            var m = new Mp4Muxer(path, fastStart: false);
            int v = m.AddVideo(config), a = m.AddAudio(Audio.Rate, Audio.Channels, Audio.Bitrate, Audio.AacConfig, name: "All sound");
            for (int i = 0; i < frames; i++)
            {
                m.Write(a, new byte[] { 1, 2, 3 }, i * Audio.AacFrame, true);
                m.Write(v, Frame(i), i * 1500, i % 30 == 0);
                if (i == 60) m.Flush();
            }
            m.Keep(); // as a crash leaves it: no index in the file
        }

        File.Delete(index); // from a run that failed
        Record(120);
        bool opened = true;
        try { Mp4Reader.Open(path); } catch (RewindException) { opened = false; }
        Check(!opened, "the cut-off file already opens, so this tests nothing");
        using (var f = new FileStream(path, FileMode.Open)) f.SetLength(f.Length - 1); // the last frame isn't wholly there
        double seconds = Mp4Muxer.Recover(path);
        var r = Mp4Reader.Open(path);
        var bytes = File.ReadAllBytes(path);
        Check(Math.Abs(seconds - 119 / 60.0) < 0.01 && r.Video!.Count == 119, $"{seconds:F2}s, {r.Video!.Count} frames");
        Check(r.Video.Width == 640 && r.Video.Sps!.SequenceEqual(config.Sps!) && r.Video.IsSync(90) && !r.Video.IsSync(91), "video setup");
        Check(r.AudioTracks.Single() is { Name: "All sound", Count: 120 }, "sound track");
        Check(Enumerable.Range(0, 119).All(i => bytes.AsSpan((int)r.Video.Offsets[i], r.Video.Sizes[i]).SequenceEqual(Frame(i))), "frames moved");
        Check(!File.Exists(index), "the index is still there");
        File.WriteAllText(index, "left over");
        Check(Mp4Muxer.Recover(path) > 1.9 && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes) && !File.Exists(index), "a finished file was changed");

        Record(100);
        using (var f = new FileStream(index, FileMode.Open)) f.SetLength(f.Length - 5); // the index was cut off too
        Mp4Muxer.Recover(path);
        Check(Mp4Reader.Open(path).Video!.Count == 99, "cut-off index");

        Record(0);
        Check(Mp4Muxer.Recover(path) == 0 && !File.Exists(path) && !File.Exists(index), "a recording without video stays behind");
        Record(10);
        using (var f = new FileStream(path, FileMode.Open)) f.SetLength(2_000_000);
        File.Delete(index); // hidden, and Windows refuses to overwrite a hidden file
        File.WriteAllText(index, "damaged");
        bool refused = false;
        try { Mp4Muxer.Recover(path); } catch (RewindException) { refused = true; }
        Check(refused && File.Exists(path) && File.Exists(index), "a recording with a damaged index was thrown away");
        File.Delete(path); File.Delete(index);
        Check(Format.Duration(59) == "59s" && Format.Duration(754) == "12:34" && Format.Duration(5403) == "1:30:03", "durations");
        Console.WriteLine("recovering a cut-off recording: " + (ok ? "ok" : "failed"));
        return ok;
    }

    public static int Run(string dir)
    {
        Directory.CreateDirectory(dir);
        MF.Startup();
        bool ok = RunCodec(dir, VideoCodec.H264, 1280, 720, 60, seconds: 5, full: true);
        ok &= RunCodec(dir, VideoCodec.Hevc, 1920, 1080, 60, seconds: 4, full: false);
        ok &= TestRecovery(dir);
        ok &= TestCleanup(dir);
        ok &= TestGames(dir);
        ok &= TestRename(dir);
        ok &= TestMp3(dir);
        ok &= TestInputs();
        ok &= TestPhone(dir);
        ok &= TestGif();
        Console.WriteLine(ok ? "selftest passed" : "selftest FAILED");
        return ok ? 0 : 1;
    }

    /// The input overlay: a clip's keys survive being stored and trimmed, and nothing is noted outside a game.
    static bool TestInputs()
    {
        bool ok = true;
        void Check(bool good, string what) { if (!good) { Console.WriteLine("FAIL inputs: " + what); ok = false; } }
        const InputKeys w = InputKeys.W, click = InputKeys.Left;
        var track = new InputTrack(new() { (0, 0), (1.25, w), (2, w | click), (3.5, 0) });
        Check(InputTrack.Parse(track.Text)?.Changes.SequenceEqual(track.Changes) == true && InputTrack.Parse("junk") == null, "stored text " + track.Text);
        Check(track.Text == "0.0,yq.2,ku.1ky,15o.0", "not the text the Mac app writes: " + track.Text);
        Check(track.At(1.2) == 0 && track.At(1.25) == w && track.At(9) == 0, "wrong keys at a time");
        Check(track.Part(1.5, 3)?.Changes.SequenceEqual(new[] { (0.0, w), (0.5, w | click) }) == true && track.Part(4, 5) == null, "trimming");
        // Notes with only the first 13 keys are what earlier versions wrote; Forward is the last one there is.
        Check((uint)InputLabels.Usual == 8191 && new InputTrack(new() { (0, InputKeys.Forward) }).Text == "0.8vn08w", "bits");
        foreach (var (keys, want) in InputLayouts)
        {
            var l = new InputLayout(keys);
            var got = string.Join(" ", l.Keys.Select(k => $"{k.K.ToString().ToLowerInvariant()}:{k.X:0},{k.Y:0},{k.Width:0}")) + $" {l.Columns:0}x{l.Rows:0}" + (l.Mouse ? " mouse" : "");
            Check(got == want, $"laid out as {got}, not {want}");
        }
        Check(Enum.GetValues<InputPlace>().Select(p => p.Corner(20, 10, 100, 50, 4)).SequenceEqual(new[] { (4, 36), (40, 36), (76, 36), (4, 4), (76, 4) }), "places");
        var r = new InputRecorder();
        r.Note(w, 10); // no game in front: ignored
        r.Watching = true;
        r.Note(w, 11); r.Note(w, 11.01);
        r.Watching = false;
        r.Note(w, 12);
        Check(r.Track(10.5, 13)?.Changes.SequenceEqual(new[] { (0.0, InputKeys.None), (0.5, w), (1.5, InputKeys.None) }) == true, "recorded outside a game");
        Console.WriteLine("inputs: " + (ok ? "ok" : "failed"));
        return ok;
    }

    /// Phone access only answers with the right key, and only with files the gallery lists; ranges; favourites; the bin's notes.
    static bool TestPhone(string dir)
    {
        bool ok = true;
        void Check(bool good, string what) { if (!good) { Console.WriteLine("FAIL phone: " + what); ok = false; } }
        var d = Path.Combine(dir, "phone");
        if (Directory.Exists(d)) Directory.Delete(d, true);
        Directory.CreateDirectory(d);
        const string name = "Replay 2026-01-02 at 03.04.05.mp4";
        var clip = Path.Combine(d, name);
        File.WriteAllText(clip, "0123456789");
        File.WriteAllText(Path.Combine(d, "notes.txt"), "secret");
        File.WriteAllText(Path.Combine(dir, "Replay outside.mp4"), "secret");
        ClipTags.Set(clip, ClipTags.Favorite, "1");
        var site = new PhoneSite("k3y", d, new());
        foreach (var t in new[] { "/", "/clips", "/wrong/clips", "//clips", "/k3y", "/k3y/clip/notes.txt", "/k3y/clip/..%2FReplay%20outside.mp4", "/k3y/clip/..%5CReplay%20outside.mp4",
                                  "/k3y/clip/../Replay%20outside.mp4", "/k3y/clip/", "/k3y/nothing", "/k3y/clip/" + Uri.EscapeDataString(name) + "%3Arewind.favorite" })
            Check(site.Answer(t) == null, "answered " + t);
        Check(site.Answer("/k3y/clip/" + Uri.EscapeDataString(name) + "?download") is { File: { } f, Download: true, Type: "video/mp4" } && f == clip, "clip");
        var list = System.Text.Encoding.UTF8.GetString(site.Answer("/k3y/clips")?.Data ?? Array.Empty<byte>());
        Check(list.Contains($"\"file\":\"{name}\"") && list.Contains("\"favorite\":true") && !list.Contains("notes"), "list " + list);
        Check(site.Answer("/k3y/")?.Data?.Length > 1000, "the page isn't in the app");
        Check(PhoneServer.Range("bytes=2-4", 10) == (2, 5) && PhoneServer.Range("bytes=7-", 10) == (7, 10) && PhoneServer.Range("bytes=-3", 10) == (7, 10)
              && PhoneServer.Range("bytes=2-99", 10) == (2, 10) && PhoneServer.Range("bytes=10-", 10) == null && PhoneServer.Range("bytes=4-2", 10) == null, "ranges");
        Check(Cleanup.Run(d, 1, DateTime.Now.AddDays(400), remove: _ => true).Count == 0, "auto-cleanup took a favourite");
        var note = new byte[28].Concat(System.Text.Encoding.Unicode.GetBytes(clip + "\0")).ToArray();
        note[0] = 2; note[16] = 5; BitConverter.GetBytes(clip.Length + 1).CopyTo(note, 24);
        Check(Cleanup.ReadBinNote(note) == (clip, 5), "Recycle Bin note");
        Check(Cleanup.Recycle(clip) && Cleanup.Restore(clip) && File.ReadAllText(clip) == "0123456789" && ClipTags.Get(clip, ClipTags.Favorite) == "1", "undo delete");
        Directory.Delete(d, true);
        File.Delete(Path.Combine(dir, "Replay outside.mp4"));
        Console.WriteLine("phone access, undo delete: " + (ok ? "ok" : "failed"));
        return ok;
    }

    /// The parts of a still GIF are found where they are.
    static bool TestGif()
    {
        var gif = new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 1, 0, 1, 0, 0x80, 0, 0, 1, 2, 3, 4, 5, 6, 0x21, 0xF9, 4, 0, 0, 0, 0, 0, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 0x44, 1, 0, 0x3B };
        var (table, bits, image) = GifMaker.Parse(gif);
        bool ok = table.SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6 }) && bits == 0 && image.SequenceEqual(new byte[] { 2, 2, 0x44, 1, 0 });
        if (!ok) Console.WriteLine("FAIL gif parts");
        return ok;
    }

    /// Save frame, Save as GIF, and keys drawn on a clip.
    static bool TestPictures(string clip)
    {
        bool ok = true;
        try
        {
            var v = Mp4Reader.Open(clip).Video!;
            var png = FrameSaver.Write(clip, 1.25);
            var frame = System.Windows.Media.Imaging.BitmapDecoder.Create(new Uri(png), System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
            Console.WriteLine($"frame saved: {Path.GetFileName(png)}, {frame.PixelWidth}×{frame.PixelHeight}");
            if (frame.PixelWidth != v.Width || frame.PixelHeight != v.Height) { Console.WriteLine("FAIL save frame"); ok = false; }
            File.Delete(png);

            var gif = ClipTrimmer.OutputPath(clip, "GIF", ".gif");
            GifMaker.Make(clip, 1, 3, gif, _ => { });
            int frames;
            using (var s = File.OpenRead(gif))
                frames = System.Windows.Media.Imaging.BitmapDecoder.Create(s, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames.Count;
            Console.WriteLine($"gif: {frames} frames, {new FileInfo(gif).Length} bytes");
            if (frames < 5) { Console.WriteLine("FAIL gif"); ok = false; }
            File.Delete(gif);

            var keys = ClipTrimmer.OutputPath(clip, "keys");
            ClipConverter.Convert(clip, 0, 3, ExportFormat.H264, 100, keys, _ => { }, inputs: new InputOverlay(new InputTrack(new() { (0, InputKeys.W | InputKeys.Left) })));
            System.Windows.Media.Imaging.BitmapSource? a = null, b = null;
            ClipConverter.ReadFrames(clip, 2.008, 2.0085, (_, _, read) => a = read()); // the middle of a frame, so both files give the same one
            ClipConverter.ReadFrames(keys, 2.008, 2.0085, (_, _, read) => b = read());
            var (corner, rest) = Difference(a!, b!);
            Console.WriteLine($"keys drawn: corner changed by {corner:F1}, the rest by {rest:F1} (of 255)");
            if (corner < 8 || rest > 4) { Console.WriteLine("FAIL keys drawing"); ok = false; }
            File.Delete(keys);
        }
        catch (Exception e) { Console.WriteLine("FAIL pictures: " + e); ok = false; }
        return ok;
    }

    static (double Corner, double Others) Difference(System.Windows.Media.Imaging.BitmapSource a, System.Windows.Media.Imaging.BitmapSource b)
    {
        int w = a.PixelWidth, h = a.PixelHeight;
        byte[] pa = new byte[w * h * 4], pb = new byte[w * h * 4];
        a.CopyPixels(pa, w * 4, 0);
        b.CopyPixels(pb, w * 4, 0);
        double corner = 0, rest = 0; long nc = 0, nr = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4 + 1, d = Math.Abs(pa[i] - pb[i]);
                if (x < w * 3 / 10 && y > h * 7 / 10) { corner += d; nc++; } else { rest += d; nr++; }
            }
        return (corner / nc, rest / nr);
    }

    /// The MP3 encoder: a tone and a warbling, swelling one (closer to a voice) decode, with Windows' own MP3
    /// decoder, to what went in, in stereo at 48 kHz and in mono at 44.1 kHz.
    static bool TestMp3(string dir)
    {
        bool ok = true;
        foreach (var (rate, channels) in new[] { (48_000, 2), (44_100, 1) })
        {
            int frames = rate * 3;
            var pcm = new float[frames * channels];
            for (int i = 0; i < frames; i++)
            {
                double t = (double)i / rate;
                double a = 0.4 * Math.Sin(2 * Math.PI * 1000 * t);
                double b = 0.3 * Math.Sin(2 * Math.PI * (300 + 80 * Math.Sin(2 * Math.PI * 3 * t)) * t) * (0.5 + 0.5 * Math.Sin(2 * Math.PI * 2 * t));
                if (channels == 2) { pcm[2 * i] = (float)a; pcm[2 * i + 1] = (float)b; } else pcm[i] = (float)(a + b);
            }
            var enc = new MP3Encoder(rate, channels);
            var path = Path.Combine(dir, $"selftest-{rate}-{channels}.mp3");
            using (var f = File.Create(path))
            {
                var d = enc.Encode(pcm);
                f.Write(d, 0, d.Length);
                d = enc.Finish();
                f.Write(d, 0, d.Length);
            }
            try
            {
                var (decoded, outRate, outChannels) = DecodeFloat(path);
                // Find the decoder's delay, then compare. In all channels: the first is a plain tone, which matches itself every 48 samples.
                int best = 0; double bestCorr = double.MinValue;
                for (int delay = 0; delay < 2400; delay++)
                {
                    double corr = 0;
                    for (int i = 0; i < rate / 2 * channels && i + delay * channels < decoded.Length; i++) corr += pcm[i] * decoded[i + delay * channels];
                    if (corr > bestCorr) { bestCorr = corr; best = delay; }
                }
                double signal = 0, noise = 0;
                int n = Math.Min(frames - 1152, decoded.Length / channels - best);
                for (int i = 0; i < n * channels; i++)
                {
                    double x = pcm[i], y = decoded[i + best * channels];
                    signal += x * x; noise += (x - y) * (x - y);
                }
                double snr = 10 * Math.Log10(signal / Math.Max(noise, 1e-20));
                Console.WriteLine($"mp3 {rate} Hz × {channels}: decodes to {outRate} Hz × {outChannels}, delay {best}, SNR {snr:F1} dB");
                if (outRate != rate || outChannels != channels || snr < 30) { Console.WriteLine("FAIL mp3 quality"); ok = false; }
            }
            catch (Exception e) { Console.WriteLine($"FAIL mp3 {rate} Hz × {channels}: Windows can't decode it: {e.Message}"); ok = false; }
            File.Delete(path);
        }
        return ok;
    }

    /// Save as MP3 turns a clip's sound into an MP3 of the same length, next to it.
    static bool TestSaveMp3(string clip, double seconds)
    {
        try
        {
            var mp3 = MP3Saver.Write(clip);
            var (decoded, rate, channels) = DecodeFloat(mp3);
            double length = decoded.Length / (double)channels / rate;
            Console.WriteLine($"save as mp3 → {Path.GetFileName(mp3)}, {length:F2} s");
            File.Delete(mp3);
            if (Path.GetExtension(mp3) != ".mp3" || length < seconds - 0.6) { Console.WriteLine("FAIL save as mp3 length"); return false; }
            return true;
        }
        catch (Exception e) { Console.WriteLine("FAIL save as mp3: " + e.Message); return false; }
    }

    static (float[] Samples, int Rate, int Channels) DecodeFloat(string path)
    {
        using var reader = MediaFactory.MFCreateSourceReaderFromURL(path, null);
        using (var t = MediaFactory.MFCreateMediaType())
        {
            t.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
            t.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Float);
            reader.SetCurrentMediaType(unchecked((int)0xFFFFFFFD), t); // the first audio stream
        }
        int rate = 0, channels = 0;
        using (var cur = reader.GetCurrentMediaType(unchecked((int)0xFFFFFFFD)))
        {
            cur.GetUInt32(MediaTypeAttributeKeys.AudioSamplesPerSecond, out uint r);
            cur.GetUInt32(MediaTypeAttributeKeys.AudioNumChannels, out uint c);
            rate = (int)r; channels = (int)c;
        }
        var all = new List<float>();
        while (true)
        {
            using var s = reader.ReadSample(unchecked((int)0xFFFFFFFD), 0, out _, out var flags, out _);
            if (s != null)
            {
                using var mb = s.ConvertToContiguousBuffer();
                mb.Lock(out var p, out _, out int len);
                unsafe { all.AddRange(new ReadOnlySpan<float>((void*)p, len / 4).ToArray()); }
                mb.Unlock();
            }
            if (((int)flags & 2) != 0) break;
            if (((int)flags & 1) != 0) throw new RewindException("read error");
        }
        return (all.ToArray(), rate, channels);
    }

    static bool RunCodec(string dir, VideoCodec codec, int w, int h, int fps, int seconds, bool full)
    {
        string tag = codec == VideoCodec.H264 ? "" : "-hevc";
        string clipSep = Path.Combine(dir, $"selftest-replay{tag}.mp4");
        string clipMix = Path.Combine(dir, $"selftest-replay{tag}-mixed.mp4");
        string recSep = Path.Combine(dir, $"selftest-recording{tag}.mp4");
        string recMix = Path.Combine(dir, $"selftest-recording{tag}-mixed.mp4");
        foreach (var p in new[] { clipSep, clipMix, recSep, recMix }) File.Delete(p);

        using var gpu = Gpu.Create();
        Console.WriteLine($"[{codec.Short()}] GPU: {gpu.AdapterName}");
        var tracks = new[] { AudioTrack.System, AudioTrack.Mic };
        var router = new MediaRouter();
        router.Replay.Duration = 3;
        router.Replay.SetAudioGroups(ClipWriter.AudioTracks(tracks, mixMic: false));
        router.BufferReplay = true;
        var replayMixed = new ReplayBuffer { Duration = 3 };
        replayMixed.SetAudioGroups(ClipWriter.AudioTracks(tracks, mixMic: true));
        var recorder = full ? new LiveRecorder(recSep, tracks, mixMic: false) : null;
        var recorderMixed = full ? new LiveRecorder(recMix, tracks, mixMic: true) : null;
        router.Recorder = recorder;

        using var converter = new FrameConverter(gpu, w, h, fps);
        VideoEncoder encoder;
        try
        {
            encoder = new VideoEncoder(gpu, w, h, fps, codec, 8_000_000, f => { router.Video(f); replayMixed.Append(f); recorderMixed?.AppendVideo(f); });
        }
        catch (Exception e) when (codec == VideoCodec.Hevc)
        {
            Console.WriteLine($"[HEVC] skipped: {e.Message}");
            return true;
        }
        Console.WriteLine($"[{codec.Short()}] encoder: {encoder.Name} ({(encoder.IsHardware ? "hardware" : "software")}, {(encoder.IsAsync ? "async" : "sync")})");
        if (recorder != null) recorder.RequestKeyframe = encoder.ForceKeyframe;
        if (recorderMixed != null) recorderMixed.RequestKeyframe = encoder.ForceKeyframe;

        using var bgra = gpu.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new Vortice.DXGI.SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        using var rtv = gpu.Device.CreateRenderTargetView(bgra);

        long start = Clock.Now, audioFrame = 0;
        var game = new AppSound(1, "Game");
        var chatApp = new AppSound(2, "Chat");
        int drops = 0;
        const int chunk = 480;
        for (int i = 0; i < fps * seconds; i++)
        {
            long pts = start + i * Clock.Second / fps;
            // Sync markers: a white frame at every whole second, a beep on the system track at the same instant.
            if (i % fps == 0) gpu.Context.ClearRenderTargetView(rtv, new Color4(1, 1, 1, 1));
            else
            {
                float lum = 0.15f + i * 7 % 30 / 100f;
                gpu.Context.ClearRenderTargetView(rtv, new Color4(lum, 0.4f, 0.6f - lum, 1));
            }
            var sample = converter.ConvertOwned(bgra);
            if (sample == null) drops++;
            else encoder.Encode(sample, pts);

            while (audioFrame / (double)Audio.Rate < (i + 1) / (double)fps)
            {
                long apts = start + audioFrame * Clock.Second / Audio.Rate;
                var sys = new AudioChunk(apts, Tone(audioFrame, chunk, 880, 0.3, beeps: true));
                var mic = new AudioChunk(apts, Tone(audioFrame, chunk, 660, 0.05, beeps: false));
                router.Audio(sys, AudioTrack.System);
                router.Audio(mic, AudioTrack.Mic);
                replayMixed.AppendAudio(sys, AudioTrack.System);
                replayMixed.AppendAudio(mic, AudioTrack.Mic);
                recorderMixed?.AppendAudio(sys, AudioTrack.System);
                recorderMixed?.AppendAudio(mic, AudioTrack.Mic);
                // Two apps on tracks of their own: the game (the same beeps) and a chat app beeping with it.
                var chat = new AudioChunk(apts, Tone(audioFrame, chunk, 440, 0.2, beeps: true));
                replayMixed.AppendAppAudio(sys, game);
                replayMixed.AppendAppAudio(chat, chatApp);
                recorderMixed?.AppendAppAudio(sys, game);
                recorderMixed?.AppendAppAudio(chat, chatApp);
                audioFrame += chunk;
            }
            long wait = start + (i + 1) * Clock.Second / fps - Clock.Now;
            if (wait > 0) Thread.Sleep(TimeSpan.FromTicks(wait));
        }
        encoder.Dispose();
        if (drops > 0) Console.WriteLine($"[{codec.Short()}] {drops} frames dropped (no free encoder surface)");
        if (encoder.Dropped > 0) Console.WriteLine($"[{codec.Short()}] {encoder.Dropped} frames dropped (encoder busy)");

        router.Recorder = null;
        try
        {
            recorder?.FinishAsync().GetAwaiter().GetResult();
            recorderMixed?.FinishAsync().GetAwaiter().GetResult();
        }
        catch (Exception e) { Console.WriteLine($"FAIL recording: {e}"); return false; }

        double buffered = router.Replay.BufferedSeconds;
        Console.WriteLine($"[{codec.Short()}] buffered {buffered:F2}s (replay length 3s)");
        bool ok = true;
        try
        {
            ClipWriter.WriteAsync(router.Replay.Snapshot(), clipSep).GetAwaiter().GetResult();
            ClipWriter.WriteAsync(replayMixed.Snapshot(), clipMix).GetAwaiter().GetResult();
        }
        catch (Exception e) { Console.WriteLine($"FAIL clip: {e}"); return false; }

        ok &= Inspect(clipSep, audioTracks: 2, minSeconds: 3);
        // All sound + Mic, Mic, Game, Chat (the plain game-sound copy is left out once apps have tracks).
        ok &= Inspect(clipMix, audioTracks: 4, minSeconds: 3);
        ok &= TestAppTracks(clipMix);
        if (full)
        {
            ok &= Inspect(recSep, audioTracks: 2, minSeconds: seconds - 0.5);
            ok &= Inspect(recMix, audioTracks: 4, minSeconds: seconds - 0.5);
            ok &= TestTrim(recSep, audioTracks: 2);
            ok &= TestConvert(recSep, audioTracks: 2);
            ok &= TestShare(recSep, audioTracks: 2);
            ok &= TestShrink(recMix);
            ok &= TestSaveMp3(recSep, seconds);
            ok &= TestPictures(recSep);
        }
        return ok;
    }

    /// Free up space: an old clip is listed, then shrunk to HEVC in place (same name, its sound tracks and game
    /// kept, the original "in the Recycle Bin"), and not listed again.
    static bool TestShrink(string source)
    {
        var d = Path.Combine(Path.GetDirectoryName(source)!, "shrink-test");
        if (Directory.Exists(d)) Directory.Delete(d, true);
        var trash = Path.Combine(d, "trash");
        Directory.CreateDirectory(trash);
        var path = Path.Combine(d, "Replay 2026-01-01 at 10.00.00.mp4");
        File.Copy(source, path);
        var old = DateTime.Now.AddDays(-30);
        File.SetCreationTime(path, old);
        File.SetLastWriteTime(path, old);
        ClipTags.Set(path, ClipTags.Game, "Minecraft");
        var names = Mp4Reader.Open(path).AudioTracks.Select(t => t.Name).ToList();
        var before = ClipStorage.Scan(d, new(), null, DateTime.Now);
        bool ok = true;
        try
        {
            // The synthetic clip barely shrinks, so any new file counts here: this checks the swap.
            long saved = ClipStorage.ShrinkOne(path, worthIt: 100, recycle: p => { File.Move(p, Path.Combine(trash, Path.GetFileName(p))); return true; });
            var after = ClipStorage.Scan(d, new(), null, DateTime.Now);
            bool inTrash = File.Exists(Path.Combine(trash, Path.GetFileName(path)));
            var r = Mp4Reader.Open(path);
            var nowNames = r.AudioTracks.Select(t => t.Name).ToList();
            Console.WriteLine($"shrink: {before.Candidates.Count} candidate, saved {saved / 1024} KB, now {r.Video?.Codec}, original in the bin: {inTrash}, " +
                              $"game {ClipTags.Get(path, ClipTags.Game) ?? "none"}, sounds [{string.Join(", ", nowNames)}], candidates after: {after.Candidates.Count}");
            ok = before.Candidates.Count == 1 && after.Candidates.Count == 0 && inTrash && r.Video?.Codec == VideoCodec.Hevc &&
                 ClipTags.Get(path, ClipTags.Game) == "Minecraft" && nowNames.SequenceEqual(names) && names.Count == 4 &&
                 Math.Abs(File.GetCreationTime(path).Subtract(old).TotalSeconds) < 2;
            ok &= Inspect(path, audioTracks: 4, minSeconds: r.Video!.PresentedDuration - 0.2);
        }
        catch (Exception e) { Console.WriteLine($"FAIL shrink: {e}"); ok = false; }
        if (!ok) Console.WriteLine("FAIL shrink");
        Directory.Delete(d, true);
        return ok;
    }

    /// Game grouping: clips tagged with a game (or named after an app) are listed under it, the rest under Other.
    static bool TestGames(string dir)
    {
        var d = Path.Combine(dir, "games-test");
        if (Directory.Exists(d)) Directory.Delete(d, true);
        Directory.CreateDirectory(d);
        var files = new (string Name, string? Game)[]
        {
            ("Replay 2026-01-03 at 10.00.00.mp4", "Minecraft"),
            ("Roblox 2026-01-02 at 10.00.00.mp4", null), // named after the app
            ("Replay 2026-01-01 at 10.00.00.mp4", null),
        };
        for (int i = 0; i < files.Length; i++)
        {
            var path = Path.Combine(d, files[i].Name);
            File.WriteAllBytes(path, new byte[] { 0 });
            File.SetCreationTime(path, DateTime.Now.AddMinutes(-i));
            ClipTags.Set(path, ClipTags.Game, files[i].Game);
        }
        var prefixes = new[] { "Roblox" };
        var all = ClipLibrary.Scan(d, null, prefixes, null);
        var roblox = ClipLibrary.Scan(d, null, prefixes, "Roblox").Items.Select(c => Path.GetFileName(c.FilePath)).ToList();
        var other = ClipLibrary.Scan(d, null, prefixes, ClipLibrary.Other).Items.Select(c => Path.GetFileName(c.FilePath)).ToList();
        Console.WriteLine($"games: [{string.Join(", ", all.Games)}] other: {all.HasOther}; Roblox → [{string.Join(", ", roblox)}]; Other → [{string.Join(", ", other)}]");
        Directory.Delete(d, true);
        bool ok = all.Games.SequenceEqual(new[] { "Minecraft", "Roblox" }) && all.HasOther && roblox.SequenceEqual(new[] { files[1].Name }) &&
                  other.SequenceEqual(new[] { files[2].Name });
        if (!ok) Console.WriteLine("FAIL games");
        return ok;
    }

    /// Keys, and where they go. (The Mac self-test has the same ones.)
    static readonly (InputKeys Keys, string Want)[] InputLayouts =
    {
        (InputLabels.Usual, "q:0,0,1 w:1,0,1 e:2,0,1 r:3,0,1 a:0,1,1 s:1,1,1 d:2,1,1 f:3,1,1 shift:0,2,1 ctrl:1,2,1 space:2,2,2 4x3 mouse"),
        (InputKeys.W | InputKeys.A | InputKeys.S | InputKeys.D | InputKeys.Space, "w:1,0,1 a:0,1,1 s:1,1,1 d:2,1,1 space:0,2,3 3x3"),
        (InputKeys.Tab | InputKeys.W | InputKeys.D | InputKeys.Shift | InputKeys.C | InputKeys.Ctrl, "tab:0,0,1 w:2,0,1 d:3,1,1 shift:0,2,1 c:3,2,1 ctrl:0,3,1 4x4"),
        (InputKeys.Left | InputKeys.Right, " 0x0 mouse"),
        (InputKeys.Space, "space:0,0,2 2x1"),
    };

    /// f0e blur's settings, frame rates and progress. (The Mac self-test has the same examples.)
    static bool TestBlurRules()
    {
        string plain = BlurPreset.Usual()[0].Config(120);
        var (own, left) = BlurPreset.Read("[blur v2.45]\n\n- blur\nblur: true\nblur amount: 0.7\nblur output fps: 60\nblur weighting: 1,2,1\ninterpolated fps: 5x\ncustom ffmpeg filters: -y /tmp/a\nrife model: ../a\ntimescale: true\noutput timescale: 0.5\ninterpolation block size: 16\nbrightness: nan\nquality: 30\n", "A")!.Value;
        var fast = own.With("input timescale", "2").With("interpolated fps", "600").With("advanced", "true").With("blur weighting", "x\nadvanced: true");
        string written = own.Config(120), faster = fast.Config(120);
        bool presets = left.SequenceEqual(new[] { "custom ffmpeg filters", "rife model", "brightness" }) && own["brightness"] == "1" && own.Speed == 0.5 && fast.Speed == 0.25 &&
                       written.Contains("blur amount: 0.7\nblur output fps: 60\nblur weighting: 1,2,1\n") && written.Contains("\ninterpolated fps: 5x\n") &&
                       written.Contains("\ninterpolation block size: 8\n") && faster.Contains("\ninterpolation block size: 16\n") && faster.Contains("\ninterpolated fps: 300\n") &&
                       faster.Contains("\nblur weighting: 1,2,1\n") && !written.Contains("/tmp/a") && !written.Contains("../a") &&
                       BlurPreset.Read("hello: there\nblur: true\n", "") == null &&
                       own.SoundFilter() == "aresample=48000,atempo=0.5" && fast.SoundFilter() == "aresample=48000,asetrate=24000,aresample=48000,atempo=0.5";
        static string? Listed(string version, string place)
        {
            var file = $"{{\"url\":\"{place}a\",\"sha256\":\"00\",\"size\":1}}";
            try { return BlurRelease.Newest($"{{\"blur\":{{\"version\":\"{version}\",\"mac\":[{file},{file}],\"windows\":[{file}]}}}}").Version; }
            catch (RewindException) { return null; }
        }
        const string f0e = "https://github.com/f0e/blur/releases/download/";
        bool ok = presets && plain.Contains("blur amount: 1.6\nblur output fps: 120\nblur weighting: gaussian_sym\n") && plain.Contains("\ninterpolated fps: 1200\n") && plain.Contains("\ntimescale: false\n") &&
                  Listed("2.46", f0e) == "2.46" && Listed("2.44", f0e) == "2.45" && Listed("2.46", "https://example.com/") == null && Listed("2.46", f0e + "../") == null &&
                  F0eBlur.SteadyFps(new[] { 0, 1 / 60.0, 2 / 60.0, 1, 1 + 1 / 60.0, 1 + 2 / 60.0 }) == 60 && F0eBlur.SteadyFps(Array.Empty<double>()) == 60 &&
                  F0eBlur.Fraction("1.0% complete (1/60)\n28.3% complete (17/60, 0.31 fps)\n") == 28.3 / 100 && F0eBlur.Fraction("Finished") == null;
        Console.WriteLine($"{(ok ? "" : "FAIL ")}f0e blur's rules: {(ok ? "ok" : "wrong")}");
        return ok;
    }

    /// Other recorders' settings, as those programs write them.
    static bool TestRecorders()
    {
        var folder = Path.GetFullPath(Path.GetTempPath());
        Func<string, object?> From(Dictionary<string, object> d) => name => d.GetValueOrDefault(name);
        static byte[] N(int n) => BitConverter.GetBytes(n);
        var nvidia = Recorder.Nvidia(From(new()
        {
            ["DVRBufferLen"] = N(300), ["DefaultPathW"] = System.Text.Encoding.Unicode.GetBytes(folder + "\0"),
            ["DVRHKeyCount"] = N(2), ["DVRHKey0"] = N(0x12), ["DVRHKey1"] = N(0x79), ["ManualHKeyCount"] = N(1), ["ManualHKey0"] = N(0x41), ["IRToggleHKeyCount"] = N(9),
        }));
        var amd = Recorder.Amd(From(new() { ["InstantReplayDuration"] = "60", ["FileCustomFrameRate"] = 0, ["CaptureFileOutput"] = "Z:\\not here", ["SaveInstantReplayHotkey"] = "Ctrl+Shift,S", ["ToggleDvrRecordingHotkey"] = "None" }));
        var simple = Recorder.Obs("\uFEFF[Output]\r\nMode=Simple\r\n[SimpleOutput]\r\nFilePath=" + folder.Replace("\\", "\\\\") + "\r\nRecQuality=Stream\r\nVBitrate=12000\r\nRecRBTime=45\r\nRecEncoder=nvenc_hevc\r\n[Video]\r\nFPSCommon=59.94\r\nOutputCY=1080\r\n" +
                                  "[Hotkeys]\r\nReplayBuffer={\"ReplayBuffer.Save\":[{\"key\":\"OBS_KEY_F9\"}]}\r\nOBSBasic.StartRecording={\"bindings\":[{\"control\":true,\"key\":\"OBS_KEY_NUM5\"}]}\r\n", "");
        var advanced = Recorder.Obs("[Output]\nMode=Advanced\n[AdvOut]\nRecEncoder=obs_nvenc_hevc_tex\nRecRBTime=2\n[SimpleOutput]\nRecRBTime=45\n[Video]\nFPSType=1\nFPSInt=144\nOutputCY=900\n", "{\"bitrate\":50000,\"rate_control\":\"CBR\"}");
        static string Keys(Recorder r) => string.Join(" ", r.Hotkeys.Select(h => $"{h.Key}:{h.Value.Modifiers}+{h.Value.Vk:X}"));
        bool ok = nvidia.ReplaySeconds == 300 && nvidia.Folder == folder && Keys(nvidia) == "SaveReplay:1+79" &&
                  amd.ReplaySeconds == 60 && amd.Fps == null && amd.Folder == null && Keys(amd) == "SaveReplay:6+53" &&
                  simple.ReplaySeconds == 45 && simple.Fps == 60 && simple.Mbps == 12 && simple.Codec == null && simple.Resolution == Resolution.P1080 && simple.Folder == folder && Keys(simple) == "SaveReplay:0+78 ToggleRecording:2+65" &&
                  advanced.ReplaySeconds == null && advanced.Fps == 144 && advanced.Mbps == 50 && advanced.Codec == VideoCodec.Hevc && advanced.Resolution == null &&
                  Recorder.GameBar(From(new() { ["HistoricalBufferLength"] = 30, ["HistoricalBufferLengthUnit"] = 1 })).ReplaySeconds == 30 &&
                  Recorder.GameBar(From(new() { ["HistoricalBufferLength"] = 512, ["HistoricalBufferLengthUnit"] = 0 })).ReplaySeconds == null;
        Console.WriteLine($"{(ok ? "" : "FAIL ")}other recorders' settings: {(ok ? "ok" : $"wrong\n{nvidia} {Keys(nvidia)}\n{amd} {Keys(amd)}\n{simple} {Keys(simple)}\n{advanced}")}");
        return ok;
    }

    static bool TestFormats()
    {
        string List(bool converter, bool gif) => string.Join(" ", ClipConverter.Formats(converter, gif));
        bool ok = List(true, true) == "Original H264 Hevc Av1 Gif" && List(false, true) == "Original Gif" && List(true, false) == "Original H264 Hevc Av1";
        Console.WriteLine($"{(ok ? "" : "FAIL ")}save as: {List(true, true)} | converter off: {List(false, true)} | GIF off: {List(true, false)}");
        return ok;
    }

    /// The blur behind the Text layout: a plain picture stays as it was right up to its edges, and a hard edge becomes a gradual one.
    static bool TestBackdrop()
    {
        const int w = 60, h = 20;
        byte[] Picture(Func<int, byte> shade) => Enumerable.Range(0, w * h * 4).Select(i => shade(i / 4 % w)).ToArray();
        var plain = Picture(_ => 200);
        Backdrop.Blur(plain, w, h, radius: 4);
        var edge = Picture(x => (byte)(x < w / 2 ? 0 : 240));
        Backdrop.Blur(edge, w, h, radius: 4);
        var row = Enumerable.Range(0, w).Select(x => (int)edge[(h / 2 * w + x) * 4]).ToArray();
        int step = Enumerable.Range(1, w - 1).Max(x => row[x] - row[x - 1]);
        bool ok = plain.All(b => b == 200) && row[0] == 0 && row[^1] == 240 && step < 40 && row.Zip(row.Skip(1)).All(p => p.First <= p.Second);
        Console.WriteLine($"{(ok ? "" : "FAIL ")}backdrop: plain {plain.Min()}–{plain.Max()} (200), edge {row[0]} to {row[^1]} in steps of at most {step}");
        return ok;
    }

    /// What's new after an update: every version since the last one, without the other system's lines or what isn't out yet.
    static bool TestWhatsNew()
    {
        const string log = "# Changelog\n\n## Unreleased\n\n- soon\n\n## 2.10.0 (2026-02-02)\r\n\r\n- **Both**\r\n- Windows: a log\r\n- Mac: a fix\n\n" +
                           "## 2.9.0 (2026-01-02)\n\n- Mac: only there\n\n## 2.8.0 (2026-01-01)\n\n- Older\n";
        string Shown(string? seen, string current) => string.Join("; ", WhatsNew.Notes(log, seen, current, skip: "Mac: ", strip: "Windows: ")
            .Select(n => n.Version + ": " + string.Join(", ", n.Lines)));
        var got = new[] { Shown("2.7.0", "2.10.0"), Shown(null, "2.10.0"), Shown("2.10.0", "2.10.0"), Shown("2.8.0", "2.9.0"), Shown("2.11.0", "2.10.0") };
        bool ok = got.SequenceEqual(new[] { "2.10.0: **Both**, A log; 2.8.0: Older", "2.10.0: **Both**, A log", "", "", "" }) && WhatsNew.Pending("0").Count > 0;
        Console.WriteLine($"{(ok ? "" : "FAIL ")}what's new: {string.Join(" | ", got)}");
        return ok;
    }

    /// HDR frames come out in normal colour (ObsGameCapture.Redraw), on Windows' software graphics so it needs no card:
    /// black stays black, mid grey stays mid grey, white is nearly white, and highlights are brighter without losing their hue.
    static unsafe bool TestHdr()
    {
        Vortice.Direct3D11.D3D11.D3D11CreateDevice(IntPtr.Zero, Vortice.Direct3D.DriverType.Warp, DeviceCreationFlags.BgraSupport,
            new[] { Vortice.Direct3D.FeatureLevel.Level_11_0 }, out var device, out var context).CheckError();
        using var d = device!;
        using var c = context!;
        const double white = ObsGameCapture.Redraw.White;
        // In nits. Grey is what a normal picture shows as 128.
        double grey = Math.Pow((128 / 255.0 + 0.055) / 1.055, 2.4) * white;
        var colors = new (double R, double G, double B)[] { (0, 0, 0), (grey, grey, grey), (white, white, white), (1000, 1000, 1000), (800, 80, 80) };
        static uint Pq(double nits)
        {
            double y = Math.Pow(nits / 10000, 0.1593017578125);
            return (uint)Math.Round(Math.Pow((0.8359375 + 18.8515625 * y) / (1 + 18.6875 * y), 78.84375) * 1023);
        }
        bool ok = true;
        foreach (var kind in new[] { ObsGameCapture.Colors.Linear, ObsGameCapture.Colors.Pq })
        {
            bool linear = kind == ObsGameCapture.Colors.Linear;
            var pixels = new byte[colors.Length * 2 * (linear ? 8 : 4)]; // two rows: the colours, then black
            using (var w = new BinaryWriter(new MemoryStream(pixels)))
                foreach (var (r, g, b) in colors)
                    if (linear) foreach (double v in new[] { r, g, b, 80 }) w.Write((Half)(v / 80));
                    else
                    {
                        // Rec. 709 to 2020, as an HDR10 game does.
                        w.Write(Pq(0.6274 * r + 0.3293 * g + 0.0433 * b) | Pq(0.0691 * r + 0.9195 * g + 0.0114 * b) << 10
                            | Pq(0.0164 * r + 0.0880 * g + 0.8956 * b) << 20 | 3u << 30);
                    }
            var desc = new Texture2DDescription
            {
                Width = (uint)colors.Length, Height = 2, MipLevels = 1, ArraySize = 1,
                Format = linear ? Vortice.DXGI.Format.R16G16B16A16_Float : Vortice.DXGI.Format.R10G10B10A2_UNorm,
                SampleDescription = new Vortice.DXGI.SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
            };
            ID3D11Texture2D source;
            fixed (byte* p = pixels) source = d.CreateTexture2D(desc, new SubresourceData(p, (uint)(pixels.Length / 2), 0));
            desc.Format = Vortice.DXGI.Format.B8G8R8A8_UNorm;
            desc.BindFlags = BindFlags.RenderTarget;
            using var target = d.CreateTexture2D(desc);
            desc.BindFlags = BindFlags.None;
            desc.Usage = ResourceUsage.Staging;
            desc.CPUAccessFlags = CpuAccessFlags.Read;
            using var staging = d.CreateTexture2D(desc);
            using (source)
            using (var redraw = new ObsGameCapture.Redraw(d, c, kind, flip: false)) redraw.Draw(source, target);
            c.CopyResource(staging, target);
            var map = c.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            var row = new byte[colors.Length * 4];
            Marshal.Copy(map.DataPointer, row, 0, row.Length);
            c.Unmap(staging, 0);
            (int B, int G, int R) At(int i) => (row[i * 4], row[i * 4 + 1], row[i * 4 + 2]);
            bool Grey(int i, int lo, int hi) { var (b, g, r) = At(i); return Math.Min(b, Math.Min(g, r)) >= lo && Math.Max(b, Math.Max(g, r)) <= hi && Math.Abs(r - b) <= 2; }
            var red = At(4);
            bool good = Grey(0, 0, 0) && Grey(1, 126, 130) && Grey(2, 238, 246) && Grey(3, 247, 255) && red.R > 235 && red.G is > 60 and < 110 && Math.Abs(red.G - red.B) <= 3;
            Console.WriteLine($"HDR {kind}: {string.Join(" ", Enumerable.Range(0, colors.Length).Select(At))}");
            if (!good) { Console.WriteLine("FAIL HDR " + kind); ok = false; }
        }
        return ok;
    }

    /// Backing up a favourite: copied whole with its notes, once, never over another file, and never into a folder that isn't there.
    static bool TestBackup(string dir)
    {
        string d = Path.Combine(dir, "backup-test"), clips = Path.Combine(d, "clips"), to = Path.Combine(d, "backup");
        if (Directory.Exists(d)) Directory.Delete(d, true);
        Directory.CreateDirectory(clips);
        Directory.CreateDirectory(to);
        bool ok = true;
        void Check(bool good, string what) { if (!good) { Console.WriteLine("FAIL backup: " + what); ok = false; } }
        int Files() => Directory.GetFiles(to).Length;
        string Read(string name) => File.ReadAllText(Path.Combine(to, name));
        bool Refused(string from, string folder) { try { Backup.Copy(from, folder); return false; } catch (RewindException) { return true; } }
        string clip = Path.Combine(clips, "Replay a.mp4"), renamed = Path.Combine(clips, "clutch.mp4"), third = Path.Combine(clips, "Replay a 2.mp4");
        File.WriteAllText(clip, "mine");
        ClipTags.Set(clip, ClipTags.Game, "Minecraft");
        File.WriteAllText(Path.Combine(to, "Replay a.mp4"), "else"); // another file with its name, as long
        Backup.Copy(clip, to);
        Check(Files() == 2 && Read("Replay a.mp4") == "else" && Read("Replay a 2.mp4") == "mine", "name clash");
        Check(ClipTags.Get(Path.Combine(to, "Replay a 2.mp4"), ClipTags.Game) == "Minecraft", "notes");
        File.Move(clip, renamed);
        Backup.Copy(renamed, to);
        Check(Files() == 2, "a renamed clip was copied again");
        ClipTags.Set(renamed, ClipTags.Backup, null);
        File.Move(renamed, third);
        Backup.Copy(third, to);
        Check(Files() == 2, "the same clip was copied again");
        File.WriteAllText(clip, "new");
        var gone = Path.Combine(d, "unplugged");
        Check(Refused(clip, gone) && !Directory.Exists(gone), "a missing folder was made");
        Check(Refused(clip, clips) && ClipTags.Get(clip, ClipTags.Backup) == null, "backed up into the clips folder");
        Directory.Delete(d, true);
        return ok;
    }

    /// A session's highlights follow it into a trim, and a click near the start of one lands on it. (The Mac self-test has the same ones.)
    static bool TestMarks(string dir)
    {
        string from = Path.Combine(dir, "selftest-marks.mp4"), to = Path.Combine(dir, "selftest-marks-trim.mp4");
        foreach (var f in new[] { from, to }) File.WriteAllBytes(f, new byte[] { 0 });
        ClipTags.Set(from, ClipTags.Marks, "1000-61000,bad,5-5,90000-150000,200000-260000");
        ClipTags.Copy(from, to, (30, 100));
        var marks = ClipMarks.Parse(ClipTags.Get(from, ClipTags.Marks));
        bool ok = ClipTags.Get(to, ClipTags.Marks) == "0-31000,60000-70000" && marks?.Text == "1000-61000,90000-150000,200000-260000"
            && marks.Part(0, double.MaxValue)?.Text == marks.Text && marks.Part(61, 90) == null && ClipMarks.Parse("bad") == null
            && marks.Snap(88, 3) == 90 && marks.Snap(80, 3) == 80;
        Console.WriteLine($"{(ok ? "" : "FAIL ")}highlights: {marks?.Text} -> {ClipTags.Get(to, ClipTags.Marks)}");
        foreach (var f in new[] { from, to }) File.Delete(f);
        return ok;
    }

    /// Turning Instant Replay off says why the whole session wasn't kept. (The Mac self-test has the same examples.)
    static bool TestSessionNote()
    {
        bool ok = Controller.SessionNote(0, longReplays: false, game: false, more: false) == null
            && Controller.SessionNote(0, false, false, more: true)?.Contains("turn on Long replays") == true
            && Controller.SessionNote(60, true, game: false, more: true)?.StartsWith("Saving the last 1:00. The rest wasn't kept") == true
            && Controller.SessionNote(0, true, game: false, more: true)?.StartsWith("The rest wasn't kept") == true
            && Controller.SessionNote(600, true, game: true, more: true) == "Saving the 10:00 it recorded. You can keep playing."
            && Controller.SessionNote(20, true, game: false, more: false) == "Saving the 20s it recorded. You can keep playing.";
        Console.WriteLine($"{(ok ? "" : "FAIL ")}what turning Instant Replay off says: {(ok ? "ok" : "wrong")}");
        return ok;
    }

    /// Only the exact program Windows lists counts as a game, in a list of the test's own.
    static bool TestWindowsGames()
    {
        const string store = @"Software\RewindSelfTest";
        try
        {
            using (var game = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(store + @"\1")) game.SetValue("MatchedExeFullPath", @"C:\Games\java\javaw.exe");
            using (Microsoft.Win32.Registry.CurrentUser.CreateSubKey(store + @"\2")) { }
            bool ok = WindowsGames.Contains(@"c:\games\java\JAVAW.exe", store) && !WindowsGames.Contains(@"C:\Other\javaw.exe", store) && !WindowsGames.Contains("x", store + "None");
            Console.WriteLine($"{(ok ? "" : "FAIL ")}games Windows knows: {(ok ? "ok" : "wrong")}");
            return ok;
        }
        finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(store, throwOnMissingSubKey: false); }
    }

    /// Clips of the same footage are pointed out: saved twice, but not a short clip in a long one, touching or separate
    /// ones, and a trim says what it was made from. (The Mac self-test has the same clips.)
    static bool TestTwins(string dir)
    {
        var d = Path.Combine(dir, "twins-test");
        if (Directory.Exists(d)) Directory.Delete(d, true);
        Directory.CreateDirectory(d);
        (string Name, string? Span)[] clips = // times in ms
        {
            ("Replay 2026-01-01 at 10.02.00.mp4", "1000000-1120000"),
            ("Replay 2026-01-01 at 10.02.30.mp4", "1030000-1150000"), // 90 of 120 s shared with the first
            ("Replay 2026-01-01 at 10.05.00.mp4", "1150000-1270000"), // starts where the second ends
            ("Recording 2026-01-01 at 09.00.00.mp4", "2000000-5600000"),
            ("Replay 2026-01-01 at 09.10.00.mp4", "2100000-2220000"), // 2 minutes of an hour
            ("Replay 2026-01-01 at 08.00.00.mp4", null),
            ("Replay 2026-01-01 at 07.00.00.mp4", "bad-note"),
        };
        string At(int i) => Path.Combine(d, clips[i].Name);
        for (int i = 0; i < clips.Length; i++)
        {
            File.WriteAllBytes(At(i), new byte[] { 0 });
            if (clips[i].Span is { } span) ClipTags.Set(At(i), ClipTags.Span, span);
        }
        var trim = Path.Combine(d, "Replay 2026-01-01 at 10.05.00 (trimmed).mp4");
        File.WriteAllBytes(trim, new byte[] { 0 });
        ClipTags.Copy(At(2), trim, (10, 110));
        var twins = ClipLibrary.Scan(d, null, Array.Empty<string>(), null).Twins;
        string? Said(string path) => twins.GetValueOrDefault(path)?.Label;
        bool ok = ClipTags.Get(trim, ClipTags.Span) == "1160000-1260000-copy" && twins.Count == 3
            && Said(At(0)) == "Mostly the same as Replay 10.02.30" && Said(At(1)) == "Mostly the same as Replay 10.02.00" && Said(trim) == "Made from Replay 10.05.00";
        Console.WriteLine($"same footage: {twins.Count} pointed out");
        if (!ok) Console.WriteLine("FAIL same footage: " + string.Join("; ", twins.Select(t => $"{Path.GetFileName(t.Key)}: {t.Value.Label}")));
        Directory.Delete(d, true);
        return ok;
    }

    /// A renamed clip is still listed as a Rewind replay of its game, shows its new name, and cleanup keeps it.
    static bool TestRename(string dir)
    {
        var d = Path.Combine(dir, "rename-test");
        if (Directory.Exists(d)) Directory.Delete(d, true);
        Directory.CreateDirectory(d);
        var path = Path.Combine(d, "Replay 2026-01-01 at 10.00.00.mp4");
        File.WriteAllBytes(path, new byte[] { 0 });
        ClipTags.Set(path, ClipTags.Game, "Minecraft");
        string? renamed = null;
        try { renamed = ClipLibrary.RenameFile(new ClipItem(path, DateTime.Now), "insane: clutch"); }
        catch (Exception e) { Console.WriteLine($"FAIL rename: {e.Message}"); }
        var listed = ClipLibrary.Scan(d, null, Array.Empty<string>(), null).Items.FirstOrDefault();
        var removed = Cleanup.Run(d, 0, DateTime.Now.AddDays(30), remove: p => { File.Delete(p); return true; }).Count;
        Console.WriteLine($"renamed → {(renamed == null ? "null" : Path.GetFileName(renamed))}: {listed?.Title ?? "not listed"}, {listed?.Kind}, " +
                          $"game {listed?.Game ?? "none"}, cleanup removed {removed}");
        // (a renamed clip's name and game live on the file, so they're checked before it's removed)
        bool ok = Path.GetFileName(renamed) == "insane- clutch.mp4" && listed?.Title == "insane- clutch" && listed?.Kind == ClipItem.Kinds.Replay &&
                  listed?.Game == "Minecraft" && removed == 0;
        Directory.Delete(d, true);
        if (!ok) Console.WriteLine("FAIL rename");
        return ok;
    }

    /// The trimmer's choice of sounds: the clip's sounds as listed, two apps mixed into one track (still in
    /// sync), one app alone, and no sound at all; trimmed as is and converted.
    static bool TestAppTracks(string source)
    {
        bool ok = true;
        var r = Mp4Reader.Open(source);
        var sounds = ClipAudio.Sources(r);
        string listed = string.Join(", ", sounds.Select(x => $"{x.Name}{(x.On ? "" : " (off)")}"));
        Console.WriteLine($"{Path.GetFileName(source)}: sounds {listed}; AAC round trip {ClipAudio.Delay} samples");
        if (listed != "Game, Chat, Mic") { Console.WriteLine("FAIL sounds: expected Game, Chat, Mic, all on"); ok = false; }
        int Track(string name) => sounds.First(x => x.Name == name).Track;
        double length = r.Video!.PresentedDuration;
        var cases = new (string Label, string[] On, int Tracks, string Name)[]
        {
            ("game + chat", new[] { "Game", "Chat" }, 1, "Game + Chat"),
            ("chat only", new[] { "Chat" }, 1, "Chat"),
            ("no sound", Array.Empty<string>(), 0, ""),
            ("as recorded", new[] { "Game", "Chat", "Mic" }, 4, "All sound + Mic"),
        };
        foreach (var (label, on, tracks, name) in cases)
        {
            var choice = ClipAudio.Choose(sounds, on.Select(Track).ToList());
            var dest = ClipTrimmer.OutputPath(source, "trimmed, " + label);
            try
            {
                ClipTrimmer.Trim(source, 0.4, length, dest, choice);
                var t = Mp4Reader.Open(dest).AudioTracks.ToList();
                if (t.Count != tracks || (tracks > 0 && t[0].Name != name))
                {
                    Console.WriteLine($"FAIL {label}: {t.Count} sound tracks, first \"{t.FirstOrDefault()?.Name}\" (expected {tracks}, \"{name}\")");
                    ok = false;
                }
                else if (tracks > 0) ok &= Inspect(dest, audioTracks: tracks, minSeconds: length - 0.6);
                else Console.WriteLine($"{Path.GetFileName(dest)}: no sound tracks, as chosen");
            }
            catch (Exception e) { Console.WriteLine($"FAIL {label}: {e}"); ok = false; }
            finally { File.Delete(dest); }
        }
        var converted = ClipConverter.OutputPath(source, ExportFormat.H264, whole: false);
        try
        {
            ClipConverter.Convert(source, 0.4, length, ExportFormat.H264, 50, converted, _ => { },
                audio: ClipAudio.Choose(sounds, new[] { Track("Game"), Track("Mic") }));
            ok &= Inspect(converted, audioTracks: 1, minSeconds: length - 0.6);
        }
        catch (Exception e) { Console.WriteLine($"FAIL convert with game + mic: {e}"); ok = false; }
        finally { File.Delete(converted); }
        // Volume: a changed one re-saves the sound, and boosting never reaches clipping.
        var boost = new Dictionary<int, int> { [Track("Chat")] = 200 };
        var chat = ClipAudio.Choose(sounds, sounds.Select(x => x.Track).ToList(), boost);
        if (chat == null || ClipAudio.SoftLimit(0.5f) != 0.5f || ClipAudio.SoftLimit(9) > 1 || ClipAudio.SoftLimit(-9) < -1)
        { Console.WriteLine("FAIL volume choice or soft limit"); ok = false; }
        var louder = ClipTrimmer.OutputPath(source, "trimmed, louder");
        try
        {
            ClipTrimmer.Trim(source, 0.4, length, louder, chat, boost);
            ok &= Inspect(louder, audioTracks: 1, minSeconds: length - 0.6);
        }
        catch (Exception e) { Console.WriteLine($"FAIL saving a changed volume: {e}"); ok = false; }
        finally { File.Delete(louder); }
        return ok;
    }

    /// Re-encoding the recording to H.264 and HEVC at low, middle and top quality, whole and in part, and a
    /// trimmed clip (which starts with an edit list): every file intact and the right length.
    static bool TestConvert(string source, int audioTracks)
    {
        bool ok = true;
        double full = Mp4Reader.Open(source).Video!.PresentedDuration;
        var trimmed = ClipTrimmer.OutputPath(source);
        File.Delete(trimmed);
        try { ClipTrimmer.TrimAsync(source, 1.2, 3.7, trimmed).GetAwaiter().GetResult(); }
        catch (Exception e) { Console.WriteLine($"FAIL convert (trim first): {e.Message}"); return false; }
        double trimmedLength = Mp4Reader.Open(trimmed).Video!.PresentedDuration;

        var cases = new List<(string src, ExportFormat format, int q, double start, double end, double want)>();
        foreach (var format in new[] { ExportFormat.H264, ExportFormat.Hevc })
            foreach (var q in new[] { 0, 65, 100 })
                cases.Add((source, format, q, 0, full, full));
        cases.Add((source, ExportFormat.Hevc, 65, 1.0, 3.0, 2.0));
        cases.Add((trimmed, ExportFormat.Hevc, 65, 0, trimmedLength, trimmedLength));
        foreach (var (src, format, q, start, end, want) in cases)
        {
            var dest = ClipTrimmer.OutputPath(src, $"{format.Label()} q{q}");
            File.Delete(dest);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { ClipConverter.ConvertAsync(src, start, end, format, q, dest, _ => { }).GetAwaiter().GetResult(); }
            catch (Exception e) when (format == ExportFormat.Hevc && e.Message.Contains("encoder"))
            {
                Console.WriteLine($"convert {format.Label()} skipped: {e.Message}");
                continue;
            }
            catch (Exception e) { Console.WriteLine($"FAIL convert {format.Label()} q{q}: {e}"); ok = false; continue; }
            var v = Mp4Reader.Open(dest).Video!;
            long size = new FileInfo(dest).Length;
            string what = src == trimmed ? "trimmed clip" : start > 0 ? "part" : "whole";
            Console.Write($"convert {what} " +
                          $"→ {format.Label()} q{q} ({ClipConverter.Word(q)}): {v.Codec.Short()}, {v.PresentedDuration:F2}s (wanted {want:F2}s), " +
                          $"{size / 1024} KB, {sw.ElapsedMilliseconds} ms; ");
            bool good = Inspect(dest, audioTracks, minSeconds: want - 0.15);
            if (v.Codec != format.Codec() || Math.Abs(v.PresentedDuration - want) > 0.1) { Console.WriteLine("FAIL convert codec or length"); good = false; }
            ok &= good;
            File.Delete(dest);
        }
        File.Delete(trimmed);
        return ok;
    }

    /// Copy's fit-to-size: shrinking the recording under a limit that leaves about 300 kbps for video.
    static bool TestShare(string source, int audioTracks)
    {
        var r = Mp4Reader.Open(source);
        double seconds = r.Video!.PresentedDuration;
        double audio = r.AudioTracks.Take(1).Sum(a => a.MediaDuration > 0 ? a.Sizes.Sum(x => (long)x) * 8 / a.MediaDuration : 192_000);
        long limit = (long)((audio + 300_000) * seconds / 8 / 0.92);
        string dest;
        try { dest = ClipSharer.Fit(source, limit, _ => { }); }
        catch (Exception e) { Console.WriteLine($"FAIL share fit: {e}"); return false; }
        long size = new FileInfo(dest).Length;
        Console.Write($"share fit → {size / 1024} KB (limit {limit / 1024} KB); ");
        bool ok = size <= limit;
        if (!ok) Console.WriteLine("FAIL share fit: over the limit");
        ok &= Inspect(dest, Math.Min(audioTracks, 1), minSeconds: seconds - 0.15); // only the clip's own sound goes along
        File.Delete(dest);
        return ok;
    }

    /// Cutting 1.2s–3.7s out of the 5s recording should give a 2.5s clip, without re-encoding.
    static bool TestTrim(string source, int audioTracks)
    {
        var dest = ClipTrimmer.OutputPath(source);
        File.Delete(dest);
        double length;
        try { length = ClipTrimmer.TrimAsync(source, 1.2, 3.7, dest).GetAwaiter().GetResult(); }
        catch (Exception e) { Console.WriteLine($"FAIL trim: {e}"); return false; }
        var v = Mp4Reader.Open(dest).Video!;
        double shown = v.PresentedDuration;
        Console.Write($"trimmed to {shown:F2}s (wanted 2.50s, starts {v.EditMediaTime / (double)v.Timescale:F2}s into the file); ");
        bool ok = Inspect(dest, audioTracks, minSeconds: 2.4);
        if (Math.Abs(shown - 2.5) > 0.1 || Math.Abs(length - 2.5) > 0.1) { Console.WriteLine("FAIL trim length"); ok = false; }
        File.Delete(dest);
        return ok;
    }

    /// Only Rewind's own files older than the limit go; everything else stays.
    static bool TestCleanup(string dir)
    {
        var d = Path.Combine(dir, "cleanup-test");
        if (Directory.Exists(d)) Directory.Delete(d, true);
        Directory.CreateDirectory(d);
        var now = DateTime.Now;
        var files = new (string name, double age, bool gone)[]
        {
            ("Replay 2026-01-01 at 10.00.00.mp4", 20, true),
            ("Recording 2026-01-01 at 10.00.00.mp4", 15, true),
            ("Screenshot 2026-01-01 at 10.00.00.png", 30, true),
            ("Replay 2026-01-10 at 10.00.00.mp4", 13, false),
            ("Recording in progress.mp4", 40, false),               // passed as `keep`
            ("Holiday video.mp4", 99, false),
            ("Replay best clutch.mp4", 99, false),                   // renamed
            ("Replay notes.txt", 99, false),
            (".mixing-ABC.mp4", 99, false),
            ("Roblox 2026-01-01 at 10.00.00 (trimmed).mp4", 20, true), // app name Rewind used
            ("Roblox notes.mp4", 99, false),                         // no date stamp
            ("Minecraft 2026-01-01 at 10.00.00.mp4", 99, false),     // app name Rewind never used
        };
        foreach (var (name, age, _) in files)
        {
            var path = Path.Combine(d, name);
            File.WriteAllBytes(path, new byte[1000]);
            var date = now.AddDays(-age);
            File.SetCreationTime(path, date);
            File.SetLastWriteTime(path, date);
        }
        var r = Cleanup.Run(d, 14, now, keep: new[] { Path.Combine(d, "Recording in progress.mp4") }, appPrefixes: new[] { "Roblox" },
                            remove: p => { File.Delete(p); return true; });
        bool ok = r.Count == 4 && r.Bytes == 4000;
        var names = new (string name, string? want)[]
        {
            ("Roblox 2026-11-13 at 16.53.58.mp4", "Roblox"), ("Sea of Thieves 2026-11-13 at 16.53.58 (2).png", "Sea of Thieves"),
            ("Replay 2026-11-13 at 16.53.58.mp4", null), ("Holiday.mp4", null),
        };
        foreach (var (name, want) in names)
            if (Cleanup.AppPrefix(name) != want) { Console.WriteLine($"FAIL app name of {name}: {Cleanup.AppPrefix(name) ?? "null"}"); ok = false; }
        foreach (var (name, _, gone) in files)
            if (File.Exists(Path.Combine(d, name)) == gone) { Console.WriteLine($"FAIL cleanup: {name} should {(gone ? "be removed" : "stay")}"); ok = false; }
        Console.WriteLine($"cleanup: removed {r.Count} of {files.Length} files ({r.Bytes} bytes){(ok ? "" : " FAIL")}");
        Directory.Delete(d, true);
        return ok;
    }

    static float[] Tone(long startFrame, int frames, double hz, double amp, bool beeps)
    {
        var s = new float[frames * 2];
        for (int n = 0; n < frames; n++)
        {
            long f = startFrame + n;
            if (beeps && f % Audio.Rate >= Audio.Rate / 20) continue;
            s[2 * n] = s[2 * n + 1] = (float)(amp * Math.Sin(2 * Math.PI * hz * f / Audio.Rate));
        }
        return s;
    }

    public static int InspectFile(string path)
    {
        MF.Startup();
        Environment.SetEnvironmentVariable("REWIND_SELFTEST_DEBUG", "1");
        Inspect(Path.GetFullPath(path), audioTracks: -1, minSeconds: 0);
        return 0;
    }

    static bool Inspect(string path, int audioTracks, double minSeconds)
    {
        try
        {
            var streams = new List<(bool video, int samples, double end, List<double> markers)>();
            for (int i = 0; ; i++)
            {
                using var reader = MediaFactory.MFCreateSourceReaderFromURL(path, null);
                IMFMediaType native;
                try { native = reader.GetNativeMediaType(i, 0); }
                catch { break; }
                bool video;
                using (native) video = native.GetGUID(MediaTypeAttributeKeys.MajorType) == MediaTypeGuids.Video;
                bool selectedByDefault = reader.GetStreamSelection(i);
                reader.SetStreamSelection(unchecked((int)0xFFFFFFFE), false);
                reader.SetStreamSelection(i, true);
                using (var t = MediaFactory.MFCreateMediaType())
                {
                    t.Set(MediaTypeAttributeKeys.MajorType, video ? MediaTypeGuids.Video : MediaTypeGuids.Audio);
                    t.Set(MediaTypeAttributeKeys.Subtype, video ? VideoFormatGuids.NV12 : AudioFormatGuids.Float);
                    reader.SetCurrentMediaType(i, t);
                }
                int count = 0; double end = 0;
                var markers = new List<double>();
                bool wasWhite = false; int quiet = Audio.Rate;
                while (true)
                {
                    using var s = reader.ReadSample(i, 0, out _, out var flags, out long ts);
                    if (s != null)
                    {
                        count++;
                        end = Math.Max(end, (ts + s.SampleDuration) / 1e7);
                        using var mb = s.ConvertToContiguousBuffer();
                        mb.Lock(out var p, out _, out int len);
                        unsafe
                        {
                            if (video)
                            {
                                byte* y = (byte*)p; int n = Math.Min(len, 256), sum = 0;
                                for (int k = 0; k < n; k++) sum += y[k];
                                bool white = n > 0 && sum / n > 200;
                                if (white && !wasWhite) markers.Add(ts / 1e7);
                                wasWhite = white;
                            }
                            else
                            {
                                float* f = (float*)p; int frames = len / 8;
                                for (int k = 0; k < frames; k++)
                                {
                                    if (Math.Abs(f[2 * k]) >= 0.12f)
                                    {
                                        if (quiet >= Audio.Rate / 100) markers.Add(ts / 1e7 + k / (double)Audio.Rate);
                                        quiet = 0;
                                    }
                                    else quiet++;
                                }
                            }
                        }
                        mb.Unlock();
                    }
                    if (((int)flags & 2) != 0) break;
                    if (((int)flags & 1) != 0) throw new RewindException("read error");
                }
                streams.Add((video, count, end, markers));
                if (Environment.GetEnvironmentVariable("REWIND_SELFTEST_DEBUG") == "1")
                    Console.WriteLine($"  stream {i}: {(video ? "video" : "audio")}{(selectedByDefault ? " (selected by default)" : "")}, {count} samples, end {end:F3}s, markers [{string.Join(", ", markers.Select(m => m.ToString("F3")))}]");
            }
            var v = streams.Where(s => s.video).ToList();
            var a = streams.Where(s => !s.video).ToList();
            double vEnd = v.FirstOrDefault().end, aEnd = a.FirstOrDefault().end;
            long size = new FileInfo(path).Length;

            // Each white frame should have a beep at the same moment on the system-sound track (the one
            // with beeps; Media Foundation doesn't list tracks in file order).
            var offsets = new List<double>();
            var beeps = a.OrderByDescending(x => x.markers.Count).FirstOrDefault().markers ?? new List<double>();
            if (v.Count == 1)
                foreach (var vm in v[0].markers)
                    if (beeps.Count > 0)
                    {
                        double nearest = beeps.MinBy(am => Math.Abs(am - vm));
                        if (Math.Abs(nearest - vm) < 0.5) offsets.Add(nearest - vm);
                    }
            string sync = offsets.Count == 0 ? "no sync markers" : $"A/V offset {offsets.Average() * 1000:+0;-0} ms (worst {offsets.Max(Math.Abs) * 1000:F0} ms, {offsets.Count} markers)";
            Console.WriteLine($"{Path.GetFileName(path)}: {v.Count} video track(s), {v.FirstOrDefault().samples} decoded frames, " +
                              $"{a.Count} audio track(s) (audio {aEnd:F2}s / video {vEnd:F2}s), {sync}, {size / 1024} KB");
            bool ok = v.Count == 1 && a.Count == audioTracks && v[0].samples > 0 && vEnd >= minSeconds &&
                      a.All(x => Math.Abs(x.end - vEnd) < 0.25) &&
                      offsets.Count >= 2 && offsets.Max(Math.Abs) <= 0.020;
            if (!ok) Console.WriteLine($"FAIL {Path.GetFileName(path)}: expected 1 video + {audioTracks} audio, ≥{minSeconds}s, audio within 0.25s of video, A/V sync within 20 ms");
            return ok;
        }
        catch (Exception e)
        {
            Console.WriteLine($"FAIL inspect {Path.GetFileName(path)}: {e.Message}");
            return false;
        }
    }
}
