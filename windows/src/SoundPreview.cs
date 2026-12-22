using System.Runtime.InteropServices;

namespace Rewind;

/// While trimming, plays the sounds that are switched on at their volumes, in time with the (muted) player: Media
/// Engine can only play a clip's first track, and never above 100%.
sealed class SoundPreview : IDisposable
{
    /// Longer clips would need too much memory to hold every track; they keep their normal sound.
    public const double MaxSeconds = 600;

    const int Block = Audio.Rate / 25, Blocks = 4; // 40 ms each
    readonly object gate = new();
    short[]?[] tracks = Array.Empty<short[]?>();
    Dictionary<int, float> gains = new();
    double position;
    long positionAt;
    bool playing;
    volatile bool stop;

    public SoundPreview(string path)
    {
        new Thread(() => Run(path)) { IsBackground = true, Name = "Rewind sound preview", Priority = ThreadPriority.AboveNormal }.Start();
    }

    /// Track → volume (1 is 100%) for the sounds to play.
    public void Choose(Dictionary<int, float> chosen) { lock (gate) gains = chosen; }

    /// Where the player is now, on every screen refresh.
    public void At(double seconds, bool isPlaying) { lock (gate) { position = seconds; positionAt = Clock.Now; playing = isPlaying; } }

    void Run(string path)
    {
        try
        {
            tracks = ClipAudio.DecodeAll(path, () => stop);
            var format = new WaveFormat { Tag = 1, Channels = 2, Rate = Audio.Rate, BytesPerSecond = Audio.Rate * 4, BlockAlign = 4, Bits = 16 };
            if (stop || waveOutOpen(out var device, unchecked((uint)-1), ref format, IntPtr.Zero, IntPtr.Zero, 0) != 0) return;
            int headerSize = Marshal.SizeOf<WaveHeader>(), bytes = Block * 4;
            var headers = new IntPtr[Blocks];
            var data = new IntPtr[Blocks];
            try
            {
                for (int i = 0; i < Blocks; i++)
                {
                    data[i] = Marshal.AllocHGlobal(bytes);
                    headers[i] = Marshal.AllocHGlobal(headerSize);
                    Marshal.StructureToPtr(new WaveHeader { Data = data[i], Length = (uint)bytes }, headers[i], false);
                    waveOutPrepareHeader(device, headers[i], headerSize);
                }
                var pcm = new short[Block * 2];
                long cursor = -1;
                int flagsAt = (int)Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Flags));
                for (int i = 0; !stop; i = (i + 1) % Blocks)
                {
                    while (!stop && (Marshal.ReadInt32(headers[i], flagsAt) & Queued) != 0) Thread.Sleep(4);
                    cursor = Fill(pcm, cursor);
                    Marshal.Copy(pcm, 0, data[i], pcm.Length);
                    waveOutWrite(device, headers[i], headerSize);
                }
            }
            finally
            {
                waveOutReset(device);
                for (int i = 0; i < Blocks; i++)
                {
                    if (headers[i] != IntPtr.Zero) waveOutUnprepareHeader(device, headers[i], headerSize);
                    Marshal.FreeHGlobal(headers[i]);
                    Marshal.FreeHGlobal(data[i]);
                }
                waveOutClose(device);
            }
        }
        catch (Exception e) { Log.Error("sound preview", e); }
    }

    /// Mixes the next block. It'll be heard once the blocks before it have played, so it's taken from that much ahead.
    long Fill(short[] pcm, long cursor)
    {
        double pos; bool on; Dictionary<int, float> mix;
        lock (gate) { pos = position + Clock.Seconds(Clock.Now - positionAt); on = playing; mix = gains; }
        if (!on) { Array.Clear(pcm); return -1; }
        long target = (long)((pos + (Blocks - 1) * Block / (double)Audio.Rate) * Audio.Rate);
        if (cursor < 0 || Math.Abs(cursor - target) > Audio.Rate / 15) cursor = target; // drifted or jumped
        for (int k = 0; k < pcm.Length; k++)
        {
            float sum = 0;
            long at = cursor * 2 + k;
            foreach (var (track, gain) in mix)
                if (track < tracks.Length && tracks[track] is { } t && at >= 0 && at < t.Length) sum += t[at] / 32768f * gain;
            pcm[k] = (short)(ClipAudio.SoftLimit(sum) * 32767);
        }
        return cursor + Block;
    }

    public void Dispose() => stop = true; // the thread closes the sound device and frees its buffers

    const int Queued = 0x10;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct WaveFormat { public ushort Tag, Channels; public int Rate, BytesPerSecond; public ushort BlockAlign, Bits, Extra; }

    [StructLayout(LayoutKind.Sequential)]
    struct WaveHeader { public IntPtr Data; public uint Length, Recorded; public IntPtr User; public uint Flags, Loops; public IntPtr Next, Reserved; }

    [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr device, uint id, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr device, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr device, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr device, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr device);
    [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr device);
}
