using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace Rewind;

/// The keys the input overlay knows. No other key is ever looked at. (The Mac app's InputLog.swift is the same.)
[Flags]
enum InputKeys : ushort
{
    None = 0, Q = 1, W = 2, E = 4, R = 8, A = 16, S = 32, D = 64, F = 128, Shift = 256, Ctrl = 512, Space = 1024, Left = 2048, Right = 4096,
}

/// What was held down during a clip, as changes: at `T` seconds into it, the keys became `Keys`.
/// Kept in the clip's `inputs` note as "milliseconds since the last change.keys", in base 36.
sealed class InputTrack(List<(double T, InputKeys Keys)> changes)
{
    public List<(double T, InputKeys Keys)> Changes { get; } = changes;

    public static InputTrack? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        long ms = 0;
        var list = new List<(double, InputKeys)>();
        foreach (var part in text.Split(','))
        {
            var p = part.Split('.');
            if (p.Length != 2 || From36(p[0]) is not { } d || From36(p[1]) is not { } k || k > ushort.MaxValue) return null;
            ms += d;
            list.Add((ms / 1000.0, (InputKeys)k));
        }
        return new InputTrack(list);
    }

    public string Text
    {
        get
        {
            long last = 0;
            return string.Join(",", Changes.Select(c =>
            {
                long ms = Math.Max((long)Math.Round(c.T * 1000), last), d = ms - last;
                last = ms;
                return To36(d) + "." + To36((long)c.Keys);
            }));
        }
    }

    const string Digits = "0123456789abcdefghijklmnopqrstuvwxyz";
    static string To36(long v)
    {
        if (v == 0) return "0";
        var s = "";
        for (; v > 0; v /= 36) s = Digits[(int)(v % 36)] + s;
        return s;
    }
    static long? From36(string s)
    {
        if (s.Length is 0 or > 10) return null;
        long v = 0;
        foreach (var ch in s) { int d = Digits.IndexOf(ch); if (d < 0) return null; v = v * 36 + d; }
        return v;
    }

    public InputKeys At(double t)
    {
        int lo = 0, hi = Changes.Count; // the last change at or before t
        while (lo < hi) { int m = (lo + hi) / 2; if (Changes[m].T <= t + 0.0005) lo = m + 1; else hi = m; }
        return lo == 0 ? InputKeys.None : Changes[lo - 1].Keys;
    }

    /// The part from `start` to `end`, timed from `start`. Null when nothing was pressed in it.
    public InputTrack? Part(double start, double end)
    {
        var part = new List<(double T, InputKeys Keys)> { (0, At(start)) };
        part.AddRange(Changes.Where(c => c.T > start && c.T < end).Select(c => (c.T - start, c.Keys)));
        return part.All(c => c.Keys == InputKeys.None) ? null : new InputTrack(part);
    }
}

/// Notes which of InputKeys are down while a game is in front (Settings → Video). It asks Windows for the keys'
/// state instead of hooking the keyboard.
sealed class InputRecorder
{
    public static InputRecorder Shared { get; } = new();
    readonly object gate = new();
    readonly List<(double T, InputKeys Keys)> changes = new(); // timed on the capture clock
    Thread? thread;
    volatile bool running, watching;
    double keepSeconds = 120, keepSince = double.MaxValue;

    /// A game is in front (and the overlay isn't): off, everything counts as released.
    public bool Watching { set => watching = value; }

    /// What a save can still ask for: this many seconds back, and everything since a recording started.
    public void Keep(double seconds, double? since) { lock (gate) { keepSeconds = seconds; keepSince = since ?? double.MaxValue; } }

    public void Start()
    {
        if (running) return;
        running = true;
        thread = new Thread(() => { while (running) { Note(Pressed(), Clock.Seconds(Clock.Now)); Thread.Sleep(8); } })
            { IsBackground = true, Name = "Rewind inputs", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    public void Stop()
    {
        if (!running) return;
        running = false;
        thread?.Join(200);
        lock (gate) changes.Clear();
    }

    public void Note(InputKeys keys, double t)
    {
        lock (gate)
        {
            if (!watching) keys = InputKeys.None;
            if (keys == (changes.Count > 0 ? changes[^1].Keys : InputKeys.None)) return;
            changes.Add((t, keys));
            if (changes.Count % 256 != 0) return;
            double old = Math.Min(t - keepSeconds - 30, keepSince);
            int i = changes.FindLastIndex(c => c.T <= old);
            if (i > 0) changes.RemoveRange(0, i);
        }
    }

    public InputTrack? Track(double start, double end)
    {
        lock (gate) return new InputTrack(changes.ToList()).Part(start, end);
    }

    /// Everything noted so far, timed on the capture clock.
    public InputTrack All() { lock (gate) return new InputTrack(changes.ToList()); }

    static readonly (int Vk, InputKeys Key)[] Keys =
    {
        (0x51, InputKeys.Q), (0x57, InputKeys.W), (0x45, InputKeys.E), (0x52, InputKeys.R), (0x41, InputKeys.A), (0x53, InputKeys.S), (0x44, InputKeys.D),
        (0x46, InputKeys.F), (0x10, InputKeys.Shift), (0x11, InputKeys.Ctrl), (0x20, InputKeys.Space), (0x01, InputKeys.Left), (0x02, InputKeys.Right),
    };

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

    static InputKeys Pressed()
    {
        var k = InputKeys.None;
        foreach (var (vk, key) in Keys) if (GetAsyncKeyState(vk) < 0) k |= key;
        return k;
    }

    /// Windows doesn't say what's a game: the app being captured, or anything filling its screen, counts.
    public static bool GameInFront(string captureAppId)
    {
        var hwnd = Native.GetForegroundWindow();
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == Environment.ProcessId || Native.ProcessPath(pid) is not { } path || AppTarget.Key(path) == "explorer.exe") return false;
        return AppTarget.Key(path) == captureAppId || Native.FillsMonitor(hwnd);
    }
}

/// The programs Windows itself has noted as games (for its Game Bar). It has them by path, so Minecraft's Java counts
/// without every other Java program counting too.
static class WindowsGames
{
    public static bool Contains(string path, string store = @"System\GameConfigStore\Children")
    {
        using var games = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(store);
        foreach (var name in games?.GetSubKeyNames() ?? Array.Empty<string>())
        {
            using var game = games!.OpenSubKey(name);
            if (path.Equals(game?.GetValue("MatchedExeFullPath") as string, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

/// Draws the keys onto NV12 video frames on the graphics card.
sealed class InputPainter : IDisposable
{
    readonly Gpu gpu;
    readonly InputTrack track;
    readonly int unit, margin;
    readonly Dictionary<InputKeys, (PointerPainter Luma, PointerPainter Chroma, int H)> pictures = new();
    readonly int height;

    public InputPainter(Gpu gpu, InputTrack track, int width, int height)
    {
        this.gpu = gpu;
        this.track = track;
        this.height = height;
        unit = Math.Max(Math.Min(width, height) / 20, 8);
        margin = unit * 8 / 10 & ~1;
    }

    /// Draws the keys held at `t` on `frame`.
    public void Paint(IMFSample frame, double t)
    {
        var keys = track.At(t);
        if (!pictures.TryGetValue(keys, out var pic)) pictures[keys] = pic = Upload(keys);
        using var buffer = frame.GetBufferByIndex(0);
        using var dxgi = buffer.QueryInterface<IMFDXGIBuffer>();
        using var tex = new ID3D11Texture2D(dxgi.GetResource(typeof(ID3D11Texture2D).GUID));
        bool array = tex.Description.ArraySize > 1;
        // An NV12 texture has two planes: brightness at full size, and color at half size. The view's format picks one.
        ID3D11RenderTargetView Plane(Vortice.DXGI.Format format) => gpu.Device.CreateRenderTargetView(tex,
            new RenderTargetViewDescription(tex, array ? RenderTargetViewDimension.Texture2DArray : RenderTargetViewDimension.Texture2D, format, 0,
                array ? dxgi.SubresourceIndex : 0, 1));
        int y = (height - margin - pic.H) & ~1;
        using (var luma = Plane(Vortice.DXGI.Format.R8_UNorm)) pic.Luma.Draw(luma, margin, y);
        using (var chroma = Plane(Vortice.DXGI.Format.R8G8_UNorm)) pic.Chroma.Draw(chroma, margin / 2, y / 2);
    }

    (PointerPainter, PointerPainter, int) Upload(InputKeys keys)
    {
        var (px, w, h) = Picture(keys, unit);
        var luma = new byte[w * h * 4];
        var chroma = new byte[w / 2 * (h / 2) * 4];
        for (int i = 0; i < w * h; i++)
        {
            int a = px[i * 4 + 3], gray = a == 0 ? 0 : Math.Min(px[i * 4] * 255 / a, 255); // the picture is gray, premultiplied
            luma[i * 4 + 2] = (byte)(16 + gray * 219 / 255); // red is what a one-channel plane takes
            luma[i * 4 + 3] = (byte)a;
        }
        for (int y = 0; y < h / 2; y++)
            for (int x = 0; x < w / 2; x++)
            {
                int o = (y * (w / 2) + x) * 4, i = (y * 2 * w + x * 2) * 4 + 3;
                chroma[o + 1] = chroma[o + 2] = 128; // no color
                chroma[o + 3] = (byte)((px[i] + px[i + 4] + px[i + w * 4] + px[i + w * 4 + 4]) / 4);
            }
        var l = new PointerPainter(gpu);
        l.SetPicture(luma, w, h);
        var c = new PointerPainter(gpu);
        c.SetPicture(chroma, w / 2, h / 2);
        return (l, c, h);
    }

    /// Q W E R / A S D F / Shift Ctrl Space, and a mouse with its two buttons. `u` is one key's size.
    public static (byte[] Pixels, int W, int H) Picture(InputKeys keys, double u)
    {
        double gap = u * 0.12, step = u + gap, inset = u * 0.03;
        int w = (int)Math.Ceiling((step * 4 + u * 1.5) / 2) * 2, h = (int)Math.Ceiling(step * 3 / 2) * 2;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            Brush on = Gray(255, 0.92), off = Gray(0, 0.45), black = Gray(0, 1), white = Gray(255, 0.95);
            var edge = new Pen(Gray(255, 0.55), u * 0.04);
            edge.Freeze();
            var face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            void Key(double x, double y, double width, InputKeys key, string label)
            {
                bool down = keys.HasFlag(key);
                dc.DrawRoundedRectangle(down ? on : off, edge, new Rect(x, y, width, u), u * 0.18, u * 0.18);
                var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, label.Length > 1 ? u * 0.3 : u * 0.5, down ? black : white, 1);
                dc.DrawText(text, new Point(x + (width - text.Width) / 2, y + (u - text.Height) / 2));
            }
            var rows = new[] { new[] { (InputKeys.Q, "Q"), (InputKeys.W, "W"), (InputKeys.E, "E"), (InputKeys.R, "R") },
                               new[] { (InputKeys.A, "A"), (InputKeys.S, "S"), (InputKeys.D, "D"), (InputKeys.F, "F") } };
            for (int r = 0; r < 2; r++)
                for (int i = 0; i < 4; i++) Key(i * step + inset, r * step + inset, u, rows[r][i].Item1, rows[r][i].Item2);
            Key(inset, step * 2 + inset, u, InputKeys.Shift, "Shift");
            Key(step + inset, step * 2 + inset, u, InputKeys.Ctrl, "Ctrl");
            Key(step * 2 + inset, step * 2 + inset, u * 2 + gap, InputKeys.Space, "Space");
            // Mouse: a rounded body whose top halves are the buttons.
            var body = new Rect(step * 4 + gap, step * 0.35, u * 1.3, step * 1.9);
            var shape = new RectangleGeometry(body, u * 0.62, u * 0.62);
            double half = body.Height * 0.42;
            dc.DrawGeometry(off, null, shape);
            dc.PushClip(shape);
            dc.DrawRectangle(keys.HasFlag(InputKeys.Left) ? on : null, edge, new Rect(body.X, body.Y, body.Width / 2, half));
            dc.DrawRectangle(keys.HasFlag(InputKeys.Right) ? on : null, edge, new Rect(body.X + body.Width / 2, body.Y, body.Width / 2, half));
            dc.Pop();
            dc.DrawGeometry(null, edge, shape);
        }
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var px = new byte[w * h * 4];
        bmp.CopyPixels(px, w * 4, 0);
        return (px, w, h);
    }

    static Brush Gray(byte v, double alpha)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)(alpha * 255), v, v, v));
        b.Freeze();
        return b;
    }

    public void Dispose()
    {
        foreach (var (l, c, _) in pictures.Values) { l.Dispose(); c.Dispose(); }
        pictures.Clear();
    }
}
