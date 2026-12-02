using Vortice.MediaFoundation;

namespace Rewind;

/// Saves a clip's sound as an MP3 next to it ("Replay 18.01.45.mp3"), with Rewind's own encoder (MP3Encoder).
/// The sound is the clip's own track, the one that plays: what you hear in the player.
static class MP3Saver
{
    /// The clip being saved, and how far along it is (0–1). Changed fires on the UI thread when either changes.
    public static string? Busy { get; private set; }
    public static double Progress { get; private set; }
    public static event Action? Changed;

    public static bool IsBusy(string path) => string.Equals(Busy, path, StringComparison.OrdinalIgnoreCase);

    /// "Save as MP3", or "MP3… 43%" while that clip is being saved.
    public static string ButtonTitle(string path) => IsBusy(path) ? $"MP3… {(int)(Progress * 100)}%" : "Save as MP3";

    public static void Save(string path)
    {
        if (Busy != null) return;
        var ui = System.Windows.Application.Current.Dispatcher;
        Busy = path;
        Progress = 0;
        Changed?.Invoke();
        Task.Run(() => Write(path, p => ui.BeginInvoke(() => { Progress = p; Changed?.Invoke(); })))
            .ContinueWith(t => ui.BeginInvoke(() =>
            {
                Busy = null;
                Changed?.Invoke();
                if (t.Exception is { } ex) { Toast.Error("Couldn't save the MP3", ex.InnerException ?? ex); return; }
                var dest = t.Result;
                Toast.Show("Saved as MP3", $"{System.IO.Path.GetFileName(dest)} · next to the clip", Sym.Music, Theme.Accent, duration: 5,
                    button: ("Show in Explorer", () => { OverlayController.Hide(); Controller.Reveal(dest); }));
            }));
    }

    /// The clip's first sound track, encoded at 192 kbps. Returns the new file. Runs off the UI thread.
    public static string Write(string path, Action<double>? progress = null, int bitrate = 192)
    {
        MF.Startup();
        double duration = 0;
        try { duration = Mp4Reader.Open(path).Video?.PresentedDuration ?? 0; } catch { }

        using var reader = MediaFactory.MFCreateSourceReaderFromURL(path, null);
        // The first audio stream is the clip's own sound.
        int stream = -1;
        for (int i = 0; ; i++)
        {
            IMFMediaType native;
            try { native = reader.GetNativeMediaType(i, 0); }
            catch { break; }
            using (native)
                if (native.GetGUID(MediaTypeAttributeKeys.MajorType) == MediaTypeGuids.Audio) { stream = i; break; }
        }
        if (stream < 0) throw new RewindException("This clip has no sound.");
        reader.SetStreamSelection(unchecked((int)0xFFFFFFFE), false); // all streams off
        reader.SetStreamSelection(stream, true);
        // Float samples at 48 kHz in stereo; if the decoder won't convert, whatever rate and channels it has.
        bool converted = TrySetType(reader, stream, Audio.Rate, 2);
        if (!converted && !TrySetType(reader, stream, 0, 0)) throw new RewindException("Couldn't decode the clip's sound.");
        int rate = Audio.Rate, channels = 2;
        using (var current = reader.GetCurrentMediaType(stream))
        {
            if (current.GetUInt32(MediaTypeAttributeKeys.AudioSamplesPerSecond, out uint r).Success && r > 0) rate = (int)r;
            if (current.GetUInt32(MediaTypeAttributeKeys.AudioNumChannels, out uint c).Success && c > 0) channels = (int)c;
        }
        if (rate is not (32_000 or 44_100 or 48_000)) throw new RewindException($"MP3 can't hold sound at {rate} Hz.");
        int outChannels = channels == 1 ? 1 : 2;
        var encoder = new MP3Encoder(rate, outChannels, bitrate);

        var dir = System.IO.Path.GetDirectoryName(path)!;
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var tmp = System.IO.Path.Combine(dir, $".{name}-{Guid.NewGuid():N}.mp3.part");
        try
        {
            using (var file = File.Create(tmp))
            {
                long done = 0;
                double lastReport = 0;
                float[] picked = Array.Empty<float>();
                while (true)
                {
                    using var sample = reader.ReadSample(stream, 0, out _, out var flags, out _);
                    if (((int)flags & 1) != 0) throw new RewindException("Couldn't decode the clip's sound.");
                    if (sample != null)
                    {
                        using var buffer = sample.ConvertToContiguousBuffer();
                        buffer.Lock(out var p, out _, out int len);
                        try
                        {
                            int frames = len / (4 * channels);
                            byte[] mp3;
                            unsafe
                            {
                                var all = new ReadOnlySpan<float>((void*)p, frames * channels);
                                if (channels == outChannels) mp3 = encoder.Encode(all);
                                else
                                {
                                    // More than two channels: keep the front left and right.
                                    if (picked.Length < frames * 2) picked = new float[frames * 2];
                                    for (int k = 0; k < frames; k++) { picked[2 * k] = all[k * channels]; picked[2 * k + 1] = all[k * channels + 1]; }
                                    mp3 = encoder.Encode(picked.AsSpan(0, frames * 2));
                                }
                            }
                            file.Write(mp3, 0, mp3.Length);
                            done += frames;
                        }
                        finally { buffer.Unlock(); }
                        double at = duration > 0 ? Math.Min(done / (duration * rate), 1) : 0;
                        if (at - lastReport >= 0.02) { lastReport = at; progress?.Invoke(at); }
                    }
                    if (((int)flags & 2) != 0) break; // end of stream
                }
                var tail = encoder.Finish();
                file.Write(tail, 0, tail.Length);
            }
            var dest = System.IO.Path.Combine(dir, name + ".mp3");
            for (int n = 2; File.Exists(dest); n++) dest = System.IO.Path.Combine(dir, $"{name} {n}.mp3");
            File.Move(tmp, dest);
            progress?.Invoke(1);
            return dest;
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// Asks for float samples, at `rate` and `channels` unless they're 0.
    static bool TrySetType(IMFSourceReader reader, int stream, int rate, int channels)
    {
        try
        {
            using var t = MediaFactory.MFCreateMediaType();
            t.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
            t.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Float);
            if (rate > 0) t.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, (uint)rate);
            if (channels > 0)
            {
                t.Set(MediaTypeAttributeKeys.AudioNumChannels, (uint)channels);
                t.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 32u);
                t.Set(MediaTypeAttributeKeys.AudioBlockAlignment, (uint)(channels * 4));
                if (rate > 0) t.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, (uint)(channels * 4 * rate));
            }
            reader.SetCurrentMediaType(stream, t);
            return true;
        }
        catch (Exception e)
        {
            Log.Info($"mp3: the decoder won't give float audio at {rate} Hz × {channels}: {e.Message}");
            return false;
        }
    }
}
